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
        default void nudgeSurfaceRestore(Input input) {}
        void inputReady(Input input, Surface surface);
        void prepared(Input input);
        void presented(Input input, boolean pano, long mediaMs, boolean switched);
        void presentedUnityRgb(Input input, long mediaMs, boolean switched);
        void depthStateChanged(Input owner, String state, String backend, String profile, String detail);
        void flatStereoPackingReady(int epoch);
        default void chromaKeyFailed(String reason, int epoch) {}
        default void colorInfoChanged(Input input, int transferCode, int colorSpace, int dataSpace,
                                      int dv5InputMode, int sourceTransfer, int codecTransfer) {}
        default void candidateColorInfoChanged(Input candidate, int transferCode, int colorSpace, int dataSpace,
                                               int dv5InputMode, int sourceTransfer, int codecTransfer) {}
        default void rvmStateChanged(int epoch, String state, int tier, float progress, String backend, float inferMs, int audioDelayMs, String detail) {}
        default void rvmShaderFailed(String reason, int epoch) {}
        void failed(Input input, String reason);
    }
    static final class Input {
        final String track, content, session;
        volatile long requestedMs;
        volatile int layout, width, height;
        volatile float pixelRatio = 1;
        volatile float frameRate;
        volatile int colorSpace = -1;
        volatile String sampleMimeType = "";
        volatile String codecs = "";
        volatile int codecColorStandard = -1;
        volatile int decoderDrops;
        volatile int sourceTransfer = -1, codecTransfer = -1;
        volatile String currentDecoderName = "pending";
        volatile String frameDecoderName = "pending";
        volatile boolean dv5Allowed;
        volatile boolean dv5StaticRestoreEnabled;
        volatile boolean dv5RestoreBlocked;
        boolean dv5FailureReported;
        volatile int hdrTransfer, dataSpace;
        volatile boolean dvProfile5;
        volatile int dv5InputMode = 1;
        boolean hasReportedColor;
        int lastReportedColorCode, lastReportedColorSpace, lastReportedDataSpace,
            lastReportedDv5Mode, lastReportedSourceTransfer, lastReportedCodecTransfer;
        boolean reducedPicoRgb;
        long statsStartNs, statsSwapNs, statsMaxSwapNs, statsLastSeq;
        int statsFrames, statsUnique, statsLayer;

        private static final int DS_STANDARD_MASK = 63 << 16;
        private static final int DS_TRANSFER_MASK = 31 << 22;

        static final class FrameMeta {
            final long releaseNs, mediaMs, ptsUs;
            final int sourceTransfer, codecTransfer, colorSpace, codecColorStandard, seekGen;
            final String sampleMimeType, codecs, decoderName;
            FrameMeta(long releaseNs, long ptsUs, int sourceTransfer, int codecTransfer,
                      String sampleMimeType, String codecs, int colorSpace, int codecColorStandard, String decoderName,
                      int seekGen) {
                this.releaseNs = releaseNs;
                this.ptsUs = ptsUs;
                this.mediaMs = ptsUs / 1000L;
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

        static boolean isDolbyVisionProfile5Codec(String codecStr) {
            if (codecStr == null || codecStr.isEmpty()) return false;
            String c = codecStr.trim().toLowerCase(java.util.Locale.ROOT);
            boolean prefix = c.startsWith("dvhe.05") || c.startsWith("dvh1.05")
                || c.startsWith("dav1.05") || c.startsWith("dva1.05");
            return prefix && (c.length() == 7 || c.charAt(7) == '.');
        }

        static boolean isNonProfile5DolbyVisionCodec(String codecStr) {
            if (codecStr == null || codecStr.isEmpty()) return false;
            String c = codecStr.trim().toLowerCase(java.util.Locale.ROOT);
            boolean dvPrefix = c.startsWith("dvhe.") || c.startsWith("dvh1.")
                || c.startsWith("dav1.") || c.startsWith("dva1.");
            return dvPrefix && !isDolbyVisionProfile5Codec(c);
        }

        /** True when a dedicated vendor Dolby Vision decoder already handles RPU reshaping & color mapping. */
        static boolean isHardwareDvDecoder(String name) {
            if (name == null || name.isEmpty()) return false;
            String n = name.trim().toLowerCase(java.util.Locale.ROOT);
            return n.contains("dolby") || n.contains(".dv.") || n.contains("_dv_")
                || n.contains("-dv-") || n.contains("dv.decoder") || n.contains("dv_decoder")
                || n.contains("dovi");
        }

        /** Returns -1 if static DV5 ICtCp restore must not run; otherwise 1 (undo BT.2020 NCL OES) or 2 (undo BT.709 OES). */
        static int detectDv5InputMode(String mime, String codecStr, int cs, int ds, int codecStd, int codecXfer) {
            return detectDv5InputMode(mime, codecStr, cs, ds, codecStd, codecXfer, "", -1);
        }

        static int detectDv5InputMode(String mime, String codecStr, int cs, int ds, int codecStd, int codecXfer, String decoder) {
            return detectDv5InputMode(mime, codecStr, cs, ds, codecStd, codecXfer, decoder, -1);
        }

        static int detectDv5InputMode(String mime, String codecStr, int cs, int ds, int codecStd, int codecXfer,
                                      String decoder, int sourceXfer) {
            // Require explicit Profile 5 codec string; never guess on generic/empty video/dolby-vision (could be P7/P8.1).
            if (!isDolbyVisionProfile5Codec(codecStr)) return -1;
            // Require confirmed non-DV decoder identity (never guess while "pending" or empty, and never double-convert hardware DV decoders).
            if (decoder == null || decoder.trim().isEmpty() || "pending".equalsIgnoreCase(decoder.trim())) return -1;
            if (isHardwareDvDecoder(decoder)) return -1;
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
            // Require confirmed PQ transfer from the resolved buffer/codec/source transfer chain so HLG or unknown transfers are never overwritten as PQ.
            int effectiveTransfer = codecXfer > 0 ? codecXfer : sourceXfer;
            if (dsTransfer != 0) {
                effectiveTransfer = dsTransfer == xferSt2084
                    ? android.media.MediaFormat.COLOR_TRANSFER_ST2084
                    : (dsTransfer == xferHlg
                        ? android.media.MediaFormat.COLOR_TRANSFER_HLG
                        : android.media.MediaFormat.COLOR_TRANSFER_SDR_VIDEO);
            }
            if (effectiveTransfer != android.media.MediaFormat.COLOR_TRANSFER_ST2084) return -1;
            // Require a known OES color standard. Only fall back to codecStd when DataSpace standard is UNSPECIFIED (0);
            // any explicit unsupported standard (BT.2020 Constant Luminance, BT.601, P3, etc.) must be rejected directly.
            if (dsStandard != 0) {
                if (dsStandard == stdBt709) return 2;
                if (dsStandard == stdBt2020) return 1;
                return -1;
            }
            if (codecStd == android.media.MediaFormat.COLOR_STANDARD_BT709) return 2;
            if (codecStd == android.media.MediaFormat.COLOR_STANDARD_BT2020) return 1;
            return -1;
        }

        int effectiveColorTransferCode() {
            return dvProfile5 ? 3 : hdrTransfer;
        }

        void resetReportedColor() {
            hasReportedColor = false;
        }

        boolean consumeColorInfoChanged() {
            int code = effectiveColorTransferCode();
            int dvMode = dvProfile5 ? dv5InputMode : 0;
            if (hasReportedColor
                    && lastReportedColorCode == code
                    && lastReportedColorSpace == colorSpace
                    && lastReportedDataSpace == dataSpace
                    && lastReportedDv5Mode == dvMode
                    && lastReportedSourceTransfer == sourceTransfer
                    && lastReportedCodecTransfer == codecTransfer) {
                return false;
            }
            hasReportedColor = true;
            lastReportedColorCode = code;
            lastReportedColorSpace = colorSpace;
            lastReportedDataSpace = dataSpace;
            lastReportedDv5Mode = dvMode;
            lastReportedSourceTransfer = sourceTransfer;
            lastReportedCodecTransfer = codecTransfer;
            return true;
        }

        void updateTransfer() {
            updateTransfer(0, false);
        }

        void reclassifyCurrentTransfer() {
            updateTransfer(dataSpace, true);
        }

        void updateTransfer(int overrideDataSpace) {
            updateTransfer(overrideDataSpace, true);
        }

        void updateTransfer(int overrideDataSpace, boolean useOverride) {
            // Prefer the transfer of the exact buffer just latched. A decoder
            // which honored KEY_COLOR_TRANSFER_REQUEST has already mapped it.
            // When useOverride=true (ImageReader / VFI path), overrideDataSpace==0 means the current
            // Image reported UNSPECIFIED and MUST NOT fall back to a stale SurfaceTexture DataSpace.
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
            int detectedDv5 = (dv5Allowed && dv5StaticRestoreEnabled)
                ? detectDv5InputMode(sampleMimeType, codecs, colorSpace, dataSpace, codecColorStandard, codecTransfer, frameDecoderName, sourceTransfer)
                : -1;
            if (detectedDv5 >= 0) {
                dvProfile5 = true;
                dv5InputMode = detectedDv5;
                hdrTransfer = 1;
            } else {
                dvProfile5 = false;
                dv5RestoreBlocked = false;
                dv5FailureReported = false;
                hdrTransfer = transfer == android.media.MediaFormat.COLOR_TRANSFER_ST2084 ? 1 :
                        transfer == android.media.MediaFormat.COLOR_TRANSFER_HLG ? 2 : 0;
            }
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
                    layer, layer < 0 ? "scene" : layer == 0 ? "vulkan" : spherical ? "pano" : "flat",
                    (frameDecoderName != null && !frameDecoderName.isEmpty()) ? frameDecoderName : currentDecoderName,
                    width, height, layout,
                    w, h, packing, sourceTransfer, codecTransfer, dataSpace,
                    dvProfile5 ? "DV5" : (hdrTransfer == 1 ? "PQ" : hdrTransfer == 2 ? "HLG" : "SDR"),
                    statsFrames * 1e9 / elapsed, statsUnique * 1e9 / elapsed, statsSwapNs * 1e-6 / statsFrames,
                    statsMaxSwapNs * 1e-6, decoderDrops));
            statsStartNs = 0;
        }
        private final ArrayDeque<FrameMeta> times = new ArrayDeque<>();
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
        // Codec metadata may arrive ahead of the image. Keep transfer, color standard, codec string, decoder, and microsecond PTS per frame.
        synchronized void metadata(long releaseNs, long ptsUs, int source, int output) {
            metadata(releaseNs, ptsUs, source, output, sampleMimeType, codecs, colorSpace, codecColorStandard, currentDecoderName);
        }
        synchronized void metadata(long releaseNs, long ptsUs, int source, int output,
                                   String mime, String codecStr, int cs, int codecStd) {
            metadata(releaseNs, ptsUs, source, output, mime, codecStr, cs, codecStd, currentDecoderName);
        }
        synchronized void metadata(long releaseNs, long ptsUs, int source, int output,
                                   String mime, String codecStr, int cs, int codecStd, String decoder) {
            if (times.size() == 32) times.removeFirst();
            times.addLast(new FrameMeta(releaseNs, ptsUs, source, output, mime, codecStr, cs, codecStd, decoder, rendererSeekGen));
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
            // MediaCodec timestamps a timed surface release in nanoseconds. Some
            // codecs use media PTS for the immediate first (possibly paused) frame.
            FrameMeta nearest = null;
            long error = Long.MAX_VALUE;
            for (FrameMeta t : times) {
                long d = Math.min(Math.abs(timestamp - t.releaseNs), Math.abs(timestamp - t.mediaMs * 1000000L));
                if (d < error) { nearest = t; error = d; }
            }
            if (nearest == null || error > 50000000 && times.size() != 1) return -1;
            while (times.removeFirst() != nearest) { /* earlier codec frames were superseded */ }
            staleSurfaceFrame = nearest.seekGen != seekGen;
            if (staleSurfaceFrame) return -1;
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
            return nearest.mediaMs;
        }
        synchronized int takeTimeAndCheckDv5(long timestamp, int imageDataSpace, long[] outMediaMs) {
            FrameMeta nearest = null;
            long error = Long.MAX_VALUE;
            for (FrameMeta t : times) {
                long d = Math.min(Math.abs(timestamp - t.releaseNs), Math.abs(timestamp - t.mediaMs * 1000000L));
                if (d < error) { nearest = t; error = d; }
            }
            if (nearest == null || error > 50000000 && times.size() != 1) {
                if (outMediaMs != null && outMediaMs.length > 0) outMediaMs[0] = -1L;
                return -1;
            }
            while (times.removeFirst() != nearest) { /* earlier codec frames were superseded */ }
            if (nearest.seekGen != seekGen) {
                if (outMediaMs != null && outMediaMs.length > 0) outMediaMs[0] = -1L;
                return -1;
            }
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
            if (outMediaMs != null && outMediaMs.length > 0) outMediaMs[0] = nearest.mediaMs;
            if (!dv5Allowed || !dv5StaticRestoreEnabled) return -1;
            return detectDv5InputMode(nearest.sampleMimeType, nearest.codecs, nearest.colorSpace,
                imageDataSpace, nearest.codecColorStandard, nearest.codecTransfer,
                nearest.decoderName, nearest.sourceTransfer);
        }
        synchronized long[] takeTimePrecise(long timestamp, int imageDataSpace) {
            FrameMeta nearest = null;
            long error = Long.MAX_VALUE;
            for (FrameMeta t : times) {
                long ptsNs = t.ptsUs * 1000L;
                long d = Math.min(Math.abs(timestamp - t.releaseNs), Math.abs(timestamp - ptsNs));
                if (d < error) { nearest = t; error = d; }
            }
            if (nearest == null || error > 50_000_000L && times.size() != 1) return null;
            while (times.removeFirst() != nearest) { /* earlier codec frames were superseded */ }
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
            updateTransfer(imageDataSpace);
            return new long[] { nearest.ptsUs, frameReleaseNs, hdrTransfer };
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
    private EGLConfig config10, config16f;
    private boolean hasNoConfigContext, hasGlColorspace, hasBt2020Pq, hasBt2020Hlg, hasScRgbLinear, hasPixelFormatFloat;
    private volatile int eglHdrCaps;
    private int flatSurfaceFormat, flatHdrOutputTransfer;
    private int panoSurfaceFormat, panoHdrOutputTransfer;
    private int lightSurfaceFormat, lightHdrOutputTransfer;
    private boolean isEs3;

    static final int SURFACE_FMT_RGBA8 = 0;
    static final int SURFACE_FMT_RGB10_A2 = 1;
    static final int SURFACE_FMT_RGBA16F = 2;
    static final int HDR_OUT_SDR = 0;
    static final int HDR_OUT_PQ = 1;
    static final int HDR_OUT_HLG = 2;
    static final int HDR_OUT_DISPLAY_P3 = 3;

    private static final int EGL_GL_COLORSPACE_KHR = 0x309D;
    private static final int EGL_GL_COLORSPACE_BT2020_PQ_EXT = 0x3340;
    private static final int EGL_GL_COLORSPACE_BT2020_HLG_EXT = 0x3540;
    private static final int EGL_GL_COLORSPACE_SCRGB_LINEAR_EXT = 0x3350;
    private static final int EGL_COLOR_COMPONENT_TYPE_EXT = 0x3339;
    private static final int EGL_COLOR_COMPONENT_TYPE_FIXED_EXT = 0x333A;
    private static final int EGL_COLOR_COMPONENT_TYPE_FLOAT_EXT = 0x333B;

    private static final int EGL_CAP_NO_CONFIG_CONTEXT = 1 << 0;
    private static final int EGL_CAP_RGB10_A2 = 1 << 1;
    private static final int EGL_CAP_RGBA16F = 1 << 2;
    private static final int EGL_CAP_BT2020_PQ = 1 << 3;
    private static final int EGL_CAP_BT2020_HLG = 1 << 4;
    private static final int EGL_CAP_SCRGB_LINEAR = 1 << 5;
    private static final int EGL_CAP_AHB_RGB10_A2 = 1 << 6;
    private static final int EGL_CAP_AHB_RGBA16F = 1 << 7;
    private static final int EGL_CAP_PROBED = 1 << 8;
    private boolean hasDepthBuffer;
    private EGLSurface idle = EGL_NO_SURFACE, flat = EGL_NO_SURFACE, pano = EGL_NO_SURFACE, light = EGL_NO_SURFACE;
    private int flatWidth, flatHeight, panoWidth, panoHeight;
    private HardwareFrames lighting;
    private NativeDepthPipeline depthPipeline;
    private NativeRvmPipeline rvmPipeline;
    private PicoMono2StereoPipeline mono2Stereo;
    private boolean preferPicoMono2Stereo = true;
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
            if (candidate != null) {
                try {
                    if (switchIfAligned()) return;
                } catch (RuntimeException e) {
                    error(candidate, e);
                }
            }
            drawActive();
            gl.postDelayed(this, 100);
        }
    };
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
    private int activeVfiSynthesizedTransfer = -1;
    private long activeVfiDisplayMediaMs = -1L;
    private long vfiPresentSeq = 1_000_000L;
    private long lastVfiLightSeq = -1L;
    private long lastRvmPresentedSlotSeq = -1L;
    private int lastRvmPresentedMaskTex = 0;
    private float lastRvmPresentedMix = -1f;
    private boolean vfiHasPresentedFrame = false;
    private float openXrRefreshHz = 0f;
    private boolean mono3dVfiClockReady;
    private double mono3dVfiClockOffsetNs;
    private int lastVfiSlotHdrTransfer = -1;
    private int lastMono3dVfiHdrTransfer = -1;
    private String hdrSource;
    private String flatVertexSource, flatFragSource;

    private static final class FlatProgram {
        final int id;
        final int[] uniform = new int[NAMES.length];
        final int position, targetY, blur, hdr, alphaA, alphaB, monoHalf;
        final int srMode, srStrength, srLuma, saturation, sharpen;
        final int panoVerticalOffset, chromaMode, chromaParams, eyeSwap;
        final int dv5OutputHdr, dv5InputMode;
        final int rvmMask, rvmParams, rvmMaskTexel;
        final int colorLut, picoColorMode;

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
            sharpen = glGetUniformLocation(id, "uPictureSharpen");
            panoVerticalOffset = glGetUniformLocation(id, "uPanoVerticalOffset");
            chromaMode = glGetUniformLocation(id, "uChromaMode");
            chromaParams = glGetUniformLocation(id, "uChromaParams");
            eyeSwap = glGetUniformLocation(id, "uEyeSwap");
            dv5OutputHdr = glGetUniformLocation(id, "uDv5OutputHdr");
            dv5InputMode = glGetUniformLocation(id, "uDv5InputMode");
            rvmMask = glGetUniformLocation(id, "uRvmMaskTex");
            rvmParams = glGetUniformLocation(id, "uRvmParams");
            rvmMaskTexel = glGetUniformLocation(id, "uRvmMaskTexel");
            colorLut = glGetUniformLocation(id, "uColorLut");
            picoColorMode = glGetUniformLocation(id, "uPicoColorMode");
        }
    }

    private FlatProgram mainProgram, fastFlatProgram, hdrMainProgram, hdrFastFlatProgram, sgsrProgram, chromaProgram, rvmProgram, dv5Program, dv5ChromaProgram;
    private boolean sgsrProgramAttempted, chromaProgramFailed, rvmProgramFailed, dv5ProgramFailed, dv5ChromaProgramFailed, hdrHighpProgramFailed;
    private int picoColorLutTex = 0;
    private boolean picoSdrColorCalibration = true;
    private int rvmConfigEpoch = 0;
    private boolean lastDrawAborted;
    private volatile boolean fp16PanoAhbFailed;
    private int fp16FallbackRetryGeneration;
    private int fp16FallbackPublishedGeneration;
    private Runnable fp16FallbackTask;
    private volatile boolean picoDv5StaticRestoreAllowed;
    private final AtomicBoolean hdrProbePosted = new AtomicBoolean(false);

    boolean isPicoSpaceProHardware() {
        return (picoMode || (bridge != null && bridge.isPicoPlayer()))
            && bridge != null && !bridge.IsPicoEmulator()
            && PicoMono2StereoPipeline.isB3110Device();
    }

    private static boolean surfaceMatchesHdrTransfer(int targetHdr, int transfer, boolean dv5) {
        if (targetHdr == HDR_OUT_SDR) return true;
        if (targetHdr == HDR_OUT_PQ) return dv5 || transfer == 1;
        if (targetHdr == HDR_OUT_HLG) return !dv5 && transfer == 2;
        if (targetHdr == 3) return !dv5 && (transfer == 1 || transfer == 2);
        return false;
    }

    private static boolean surfaceMatchesHdrOutput(int targetHdr, Input input) {
        if (targetHdr == HDR_OUT_SDR) return true;
        if (input == null) return false;
        return surfaceMatchesHdrTransfer(targetHdr, input.hdrTransfer, input.dvProfile5);
    }

    private boolean flatTargetIsDirectHdr(Input input) {
        return isPicoSpaceProHardware()
            && !panoMode
            && picoPanoramaVersion == 0
            && !picoSceneVideo
            && !picoMeshOutput
            && flat != EGL_NO_SURFACE
            && flatHdrOutputTransfer > 0
            && input != null && !input.dvProfile5
            && surfaceMatchesHdrOutput(flatHdrOutputTransfer, input);
    }

    private static boolean flatTransferMatchesSlot(int targetHdr, int slotTransfer) {
        if (targetHdr == HDR_OUT_DISPLAY_P3) return slotTransfer == 1 || slotTransfer == 2;
        return targetHdr > 0 && slotTransfer == targetHdr;
    }

    private boolean vfiShouldPreserveHdr(Input input, int slotTransfer) {
        if (input == null || input.dvProfile5 || (slotTransfer != 1 && slotTransfer != 2)) return false;
        // ZipDepth forward mesh (NativeDepthPipeline.MESH_FS) samples vfiRgbTexture directly as SDR without FlatVideo's LUT.
        if (input.layout == 0 && depthPipeline != null && depthPipeline.isActiveOrExiting()) return false;
        if (flatTargetIsDirectHdr(input) && flatTransferMatchesSlot(flatHdrOutputTransfer, slotTransfer)) {
            return true;
        }
        // Curved screen (picoSceneVideo) and Unity mesh (picoMeshOutput) render through the B3110 Display P3 LUT
        // in draw() (output == 2 && unityOnly), so VFI frames must also preserve 10-bit PQ/HLG to match keyframes.
        return isPicoSpaceProHardware()
            && picoColorLutTex != 0
            && !panoMode
            && picoPanoramaVersion == 0
            && (picoSceneVideo || picoMeshOutput);
    }

    void setPicoDv5StaticRestoreAllowed(boolean allowed) {
        picoDv5StaticRestoreAllowed = allowed;
        gl.post(() -> {
            if (active != null) {
                active.dv5StaticRestoreEnabled = allowed;
                if (picoMode) {
                    boolean wasDv5 = active.dvProfile5;
                    active.reclassifyCurrentTransfer();
                    notifyColorInfoIfChanged(active);
                    if (active != pendingPicoSwitch) {
                        if (!wasDv5 && active.dvProfile5) {
                            disableActive3DForDv5(active);
                            syncVfiSurfaceRoute();
                        } else if (wasDv5 && !active.dvProfile5) {
                            syncVfiSurfaceRoute();
                        }
                    }
                }
                drawActive(true);
            }
            if (pendingPicoSwitchPrevious != null) {
                pendingPicoSwitchPrevious.dv5StaticRestoreEnabled = allowed;
                if (picoMode) {
                    pendingPicoSwitchPrevious.reclassifyCurrentTransfer();
                    pendingPicoSwitchPrevious.resetReportedColor();
                }
            }
            if (candidate != null) {
                candidate.dv5StaticRestoreEnabled = allowed;
                if (picoMode) {
                    candidate.reclassifyCurrentTransfer();
                    candidate.resetReportedColor();
                }
            }
        });
    }

    private void disableActive3DForDv5(Input owner) {
        if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
            rvmPipeline.disable(true, "dv5_unsupported");
            rvmOwner = null;
        }
        boolean had3d = isMono2StereoBusy()
            || (depthPipeline != null && depthPipeline.isActiveOrExiting())
            || syncActive;
        disableMono2Stereo(true, true);
        if (depthPipeline != null && depthPipeline.isActiveOrExiting()) depthPipeline.disable(true);
        if (syncActive) exitSyncImmediate(true);
        if (had3d && owner != null) {
            depthOwner = null;
            events.depthStateChanged(owner, "error", "None", "None", "dv5_unsupported");
        }
    }

    private void cancelFp16FallbackRetry() {
        if (fp16FallbackTask != null) {
            gl.removeCallbacks(fp16FallbackTask);
            fp16FallbackTask = null;
        }
    }

    private void retryFp16FallbackDraw(int expectedPanoVersion, int gen, int attemptsLeft) {
        if (program == 0 || expectedPanoVersion != picoPanoramaVersion
                || gen != fp16FallbackRetryGeneration || fp16FallbackPublishedGeneration >= gen) {
            fp16FallbackTask = null;
            return;
        }
        try {
            recreateLightingSurfaceIfNeeded(active);
            boolean drew = active != null && active.live && active.frameMs >= 0 && present(active, false, true);
            if (fp16FallbackPublishedGeneration < gen && attemptsLeft > 0) {
                long delayMs = drew ? 120L : 25L;
                fp16FallbackTask = () -> retryFp16FallbackDraw(expectedPanoVersion, gen, attemptsLeft - 1);
                gl.postDelayed(fp16FallbackTask, delayMs);
            } else {
                fp16FallbackTask = null;
            }
        } catch (RuntimeException e) {
            fp16FallbackTask = null;
            error(active, e);
        }
    }

    void onFp16AhbImportFailed() {
        fp16PanoAhbFailed = true;
        gl.post(() -> {
            if (program == 0) return;
            if (lightSurfaceFormat == SURFACE_FMT_RGBA16F || (lighting != null && lighting.formatCode == SURFACE_FMT_RGBA16F)) {
                Log.w("PicoHdr", "FP16 AHB Vulkan/Unity import failed; latching RGBA8 and redrawing active frame until published");
                final int gen = ++fp16FallbackRetryGeneration;
                cancelFp16FallbackRetry();
                retryFp16FallbackDraw(picoPanoramaVersion, gen, 12);
            }
        });
    }

    void resendActiveColorInfo(Input expected) {
        gl.post(() -> {
            if (active == null || (expected != null && active != expected)) return;
            active.resetReportedColor();
            notifyColorInfoIfChanged(active);
        });
    }

    private boolean picoGpuDepth;
    void enablePicoMode(boolean gpuDepth) {
        gl.post(() -> {
            picoMode = true;
            picoGpuDepth = gpuDepth;
        });
    }
    private static final String[] NAMES = {"uTexture","uAspectRatio","uCornerRNorm","uFeatherWidth","uCrop","uLayout",
        "uTexel","uTransform","uTransition","uOutput","uImmersive","uSliderValue","uPreviewMode","uPreviewHorizontalFov","uFlatten","uFxOriginOffset","uPanoDisparity","uPanoZoom","uRelightBlend",
        "uWarpMapTex","uCutGuardTex","uOnDevice3D","uDepthMix","uWarpScale","uWarpBias","uWarpTexSize",
        "uHeldFrame","uHeldY","uHeldUV","uSyncPulse","uSyncWave","uOutwardPad","uSharedMono","uPicoPanoWrap","uRoomTransmission",
        "uLightFootprint"};
    private int program;
    private volatile Input active, pendingPicoSwitch;
    private Input candidate, pendingPicoSwitchPrevious;
    private int pendingPicoSwitchPrevGen = -1;
    String glActiveTrackId() {
        Input a = active;
        return (a != null && a.live) ? a.track : "";
    }
    // eglSwapBuffers only queues an image. A dropped fence or a busy Vulkan
    // import must not lose the one switch acknowledgement for the spare slot.
    // Keep retrying a held image briefly as both decoders can be paused.
    private void retryPicoSwitch(Input input, int attempts) {
        gl.postDelayed(() -> {
            if (input != pendingPicoSwitch || input != active || !input.live) return;
            if (attempts > 0) {
                drawActive();
                // After the final draw (attempts == 1), wait 300ms (>250ms PICO fence timeout)
                // so its async onPublished callback can still acknowledge before declaring timeout.
                retryPicoSwitch(input, attempts - 1);
            } else {
                // All 20 attempts + final async publish grace window elapsed with zero confirmed AHB publish.
                // Never fake events.presented(..., true); roll GL back to previous active track and fail candidate.
                pendingPicoSwitch = null;
                Input prev = pendingPicoSwitchPrevious;
                int restoreGen = pendingPicoSwitchPrevGen;
                pendingPicoSwitchPrevious = null;
                pendingPicoSwitchPrevGen = -1;
                try {
                    if (prev != null && prev.live) {
                        rollbackPendingPicoSwitch(prev, restoreGen);
                    }
                } finally {
                    events.failed(input, "PICO_SWITCH_PUBLISH_TIMEOUT");
                }
            }
        }, attempts > 0 ? 100 : 300);
    }
    private void rollbackPendingPicoSwitch(Input prev, int restoreGen) {
        if (restoreGen > 0 && rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
            outputGeneration = restoreGen;
        }
        active = prev;
        active.dv5StaticRestoreEnabled = picoDv5StaticRestoreAllowed;
        if (picoMode) {
            active.reclassifyCurrentTransfer();
            if (active.dvProfile5) {
                disableActive3DForDv5(active);
            }
        }
        active.resetReportedColor();
        notifyColorInfoIfChanged(active);
        syncVfiSurfaceRoute();
        revalidateHeldRvmSlotAfterRollback();
        drawActive(true);
    }
    private boolean acknowledgePicoSwitch(Input input) {
        if (pendingPicoSwitch != input) return false;
        pendingPicoSwitch = null;
        pendingPicoSwitchPrevious = null;
        pendingPicoSwitchPrevGen = -1;
        if (input == active) {
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                if (vfiRing != null) vfiRing.flushFrames();
                activeVfiKeyframeSlot = null;
                activeVfiDisplayMediaMs = -1L;
                resetRvmPresentTracking();
            }
            applyRvmTrackTransition(input);
        }
        return true;
    }
    private void applyRvmTrackTransition(Input target) {
        if (target == null) return;
        if (target.dvProfile5) {
            disableActive3DForDv5(target);
            syncVfiSurfaceRoute();
            return;
        }
        if (rvmPipeline == null || !rvmPipeline.isActiveOrExiting()) return;
        rvmOwner = target;
        rvmPipeline.onDiscontinuity(outputGeneration, target.content + "|" + target.session,
            projection, target.layout, target.width, target.height);
        syncVfiSurfaceRoute();
    }
    private void revalidateHeldRvmSlotAfterRollback() {
        if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
            rvmPipeline.reanchorStallTimers();
        }
        try {
            if (isRvmRingRoutingActive() && vfiRing != null) {
                if (activeVfiKeyframeSlot == null || activeVfiKeyframeSlot.state != VfiFrameRing.SLOT_READY
                        || activeVfiKeyframeSlot.mediaMs != activeVfiDisplayMediaMs) {
                    activeVfiKeyframeSlot = vfiRing.latestReadySlot();
                    activeVfiDisplayMediaMs = activeVfiKeyframeSlot != null ? activeVfiKeyframeSlot.mediaMs : -1L;
                    if (activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.oesTex != 0
                            && active != null && active.live && program != 0
                            && rvmPipeline != null && rvmPipeline.isEnabled()) {
                        long slotPtsUs = activeVfiKeyframeSlot.ptsUs >= 0L
                            ? activeVfiKeyframeSlot.ptsUs
                            : (activeVfiDisplayMediaMs >= 0L ? activeVfiDisplayMediaMs * 1000L : -1L);
                        if (!rvmPipeline.hasMatchedMask(slotPtsUs, outputGeneration)) {
                            rvmPipeline.onDiscontinuity(outputGeneration, active.content + "|" + active.session,
                                projection, active.layout, active.width, active.height);
                            current(idle);
                            rvmPipeline.onFrameArrived(activeVfiKeyframeSlot.oesTex, activeVfiKeyframeSlot.matrix,
                                activeVfiKeyframeSlot.hdrTransfer, active.width, active.height, active.layout,
                                projection, activeVfiKeyframeSlot.seq, activeVfiKeyframeSlot.mediaMs,
                                outputGeneration, active.content + "|" + active.session);
                            vfiRing.markSlotSampledByGpu(activeVfiKeyframeSlot);
                        }
                    }
                }
            } else if (active != null && active.live && active.texture != 0 && active.frameMs >= 0 && program != 0
                    && !active.staleSurfaceFrame && !active.isAwaitingSeekFrame(System.nanoTime())
                    && rvmPipeline != null && rvmPipeline.isEnabled()
                    && !rvmPipeline.isLatestCapturedFrame(active.frameSeq, outputGeneration)
                    && !rvmPipeline.hasMatchedMask(active.frameMs * 1000L, outputGeneration)) {
                rvmPipeline.onDiscontinuity(outputGeneration, active.content + "|" + active.session,
                    projection, active.layout, active.width, active.height);
                current(idle);
                rvmPipeline.onFrameArrived(active.texture, active.matrix, active.hdrTransfer,
                    active.width, active.height, active.layout, projection,
                    active.frameSeq, active.frameMs, outputGeneration, active.content + "|" + active.session);
            }
        } catch (RuntimeException e) {
            Log.w("VideoOutput", "RVM rollback resubmit failed, disabling RVM", e);
            if (rvmPipeline != null) rvmPipeline.disable(true, "rvm_rollback_error");
            rvmOwner = null;
        }
        scheduleRvmPumpIfNeeded();
    }
    private Input depthOwner;
    private Input rvmOwner;
    private boolean panoMode, flatEnabled, unityRgbEnabled, unityRgbHighRes;
    private boolean flatMonoHalfAllowed, flatLastDrawnMonoHalf;
    private int pendingStereoPackingEpoch = -1;
    private int unityRgbMaxW = 1280, unityRgbMaxH = 720;
    private int outputGeneration = 1;
    private int projection;
    private float corner=.08f, feather=.084f, crop=.015f, panoDisparity=0f, panoZoom=1.0f, panoVerticalOffset=0f, immersive, slider=.61146724f, relightBlend=0f, outwardPad=0f, blur, screenAspect;
    private float roomTransmission=1f;
    private float pictureSaturation = 1.0f;
    private float pictureSharpen;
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
    private long lastDecoderFrameNs;
    private long lastFlatSwapNs;
    private long lastLightingExportNs;
    private float observedFlatHz;
    private boolean geometryDrawScheduled;
    private boolean depthPumpScheduled;
    private long depthPumpDueNs;
    private boolean rvmPumpScheduled;
    private long rvmPumpDueNs;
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
    private final AtomicBoolean rvmWakeupPending = new AtomicBoolean(false);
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
        if (ok[0] == 0) {
            String log = glGetShaderInfoLog(id);
            glDeleteShader(id);
            throw new IllegalStateException(log);
        }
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
        String eglExts = eglQueryString(display, EGL_EXTENSIONS);
        boolean spacePro = isPicoSpaceProHardware();
        hasNoConfigContext = spacePro && hasEglExtension(eglExts, "EGL_KHR_no_config_context");
        hasGlColorspace = spacePro && hasEglExtension(eglExts, "EGL_KHR_gl_colorspace");
        hasBt2020Pq = spacePro && hasEglExtension(eglExts, "EGL_EXT_gl_colorspace_bt2020_pq");
        hasBt2020Hlg = spacePro && hasEglExtension(eglExts, "EGL_EXT_gl_colorspace_bt2020_hlg");
        hasScRgbLinear = spacePro && hasEglExtension(eglExts, "EGL_EXT_gl_colorspace_scrgb_linear");
        hasPixelFormatFloat = spacePro && hasEglExtension(eglExts, "EGL_EXT_pixel_format_float");
        idle = eglCreatePbufferSurface(display,config,new int[]{EGL_WIDTH,1,EGL_HEIGHT,1,EGL_NONE},0);
        check(idle != EGL_NO_SURFACE, "idle pbuffer");
        boolean noConfigCurrent = false;
        if (spacePro && es3 && hasNoConfigContext) {
            try {
                if (PlayerAPI.createNoConfigEglContext(display.getNativeHandle(), idle.getNativeHandle(), 3)) {
                    EGLContext currentCtx = eglGetCurrentContext();
                    if (currentCtx != null && !EGL_NO_CONTEXT.equals(currentCtx)) {
                        egl = currentCtx;
                        noConfigCurrent = true;
                    } else {
                        PlayerAPI.destroyCurrentEglContext(display.getNativeHandle());
                        hasNoConfigContext = false;
                    }
                } else {
                    hasNoConfigContext = false;
                }
            } catch (Throwable t) {
                Log.w("PicoHdr", "No-config EGL context unavailable, falling back to default EGLConfig", t);
                hasNoConfigContext = false;
                egl = EGL_NO_CONTEXT;
            }
        }
        if (es3 && egl == EGL_NO_CONTEXT) egl = eglCreateContext(display,config,EGL_NO_CONTEXT,new int[]{EGL_CONTEXT_CLIENT_VERSION,3,EGL_NONE},0);
        isEs3 = (egl != EGL_NO_CONTEXT);
        if (egl == EGL_NO_CONTEXT) egl = eglCreateContext(display,config,EGL_NO_CONTEXT,new int[]{EGL_CONTEXT_CLIENT_VERSION,2,EGL_NONE},0);
        check(egl != EGL_NO_CONTEXT, "create context");
        if (spacePro) {
            probeHdrConfigs();
        } else {
            eglHdrCaps = EGL_CAP_PROBED;
        }
        if (!noConfigCurrent) current(idle);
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
        if (spacePro && isEs3) {
            picoColorLutTex = createPicoColorLutTexture();
        }
        String baseFlatFrag = flatFragBaseSource();
        mainProgram = linkFlatProgram(baseFlatFrag);
        program = mainProgram.id;
        try {
            fastFlatProgram = linkFlatProgram(injectDefine(baseFlatFrag, "#define ABPLAYER_FAST_FLAT"));
        } catch (RuntimeException e) {
            Log.w("VideoOutput", "Fast flat shader compilation failed, using main shader", e);
            fastFlatProgram = null;
        }
        depthPipeline = new NativeDepthPipeline(context, isEs3, quad, (state, backend, profile, detail) ->
            events.depthStateChanged(depthOwner, state, backend, profile, detail), depthWakeupBridge);
        depthPipeline.hdrSource = hdrSource;
        depthPipeline.sharpenSource = flatFragSource.substring(flatFragSource.indexOf("// BEGIN_PICTURE_SHARPEN"),
            flatFragSource.indexOf("// END_PICTURE_SHARPEN"));
        depthPipeline.setPicoDepthSharpness(picoDepthSharpness);
        if (spacePro) {
            rvmPipeline = new NativeRvmPipeline(context, isEs3, quad, hdrSource,
                (state, tier, progress, backend, inferMs, audioDelayMs, detail) ->
                    events.rvmStateChanged(rvmConfigEpoch, state, tier, progress, backend, inferMs, audioDelayMs, detail),
                rvmWakeupBridge);
        }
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

    private static boolean hasEglExtension(String exts, String name) {
        if (exts == null || name == null) return false;
        int start = 0;
        int len = name.length();
        while ((start = exts.indexOf(name, start)) >= 0) {
            boolean leftOk = start == 0 || exts.charAt(start - 1) == ' ';
            int end = start + len;
            boolean rightOk = end == exts.length() || exts.charAt(end) == ' ';
            if (leftOk && rightOk) return true;
            start = end;
        }
        return false;
    }

    private EGLConfig chooseExactConfig(int rBits, int gBits, int bBits, int aBits, boolean isFloat) {
        if (!isEs3) return null;
        int[] attribs = isFloat
            ? new int[] {
                EGL_RENDERABLE_TYPE, EGLExt.EGL_OPENGL_ES3_BIT_KHR,
                EGL_SURFACE_TYPE, EGL_WINDOW_BIT,
                EGL_RED_SIZE, rBits, EGL_GREEN_SIZE, gBits, EGL_BLUE_SIZE, bBits, EGL_ALPHA_SIZE, aBits,
                EGL_COLOR_COMPONENT_TYPE_EXT, EGL_COLOR_COMPONENT_TYPE_FLOAT_EXT,
                EGL_NONE
            }
            : new int[] {
                EGL_RENDERABLE_TYPE, EGLExt.EGL_OPENGL_ES3_BIT_KHR,
                EGL_SURFACE_TYPE, EGL_WINDOW_BIT,
                EGL_RED_SIZE, rBits, EGL_GREEN_SIZE, gBits, EGL_BLUE_SIZE, bBits, EGL_ALPHA_SIZE, aBits,
                EGL_NONE
            };
        EGLConfig[] candidates = new EGLConfig[32];
        int[] count = new int[1];
        if (!eglChooseConfig(display, attribs, 0, candidates, 0, candidates.length, count, 0) || count[0] <= 0) {
            return null;
        }
        int[] val = new int[1];
        int n = Math.min(count[0], candidates.length);
        for (int i = 0; i < n; i++) {
            EGLConfig c = candidates[i];
            if (c == null) continue;
            if (!eglGetConfigAttrib(display, c, EGL_RED_SIZE, val, 0) || val[0] != rBits) continue;
            if (!eglGetConfigAttrib(display, c, EGL_GREEN_SIZE, val, 0) || val[0] != gBits) continue;
            if (!eglGetConfigAttrib(display, c, EGL_BLUE_SIZE, val, 0) || val[0] != bBits) continue;
            if (!eglGetConfigAttrib(display, c, EGL_ALPHA_SIZE, val, 0) || val[0] != aBits) continue;
            if (hasPixelFormatFloat && eglGetConfigAttrib(display, c, EGL_COLOR_COMPONENT_TYPE_EXT, val, 0)) {
                int expectedType = isFloat ? EGL_COLOR_COMPONENT_TYPE_FLOAT_EXT : EGL_COLOR_COMPONENT_TYPE_FIXED_EXT;
                if (val[0] != expectedType) continue;
            }
            return c;
        }
        return null;
    }

    private void probeHdrConfigs() {
        config10 = isEs3 ? chooseExactConfig(10, 10, 10, 2, false) : null;
        config16f = (isEs3 && hasPixelFormatFloat) ? chooseExactConfig(16, 16, 16, 16, true) : null;
        boolean ahb10 = false;
        boolean ahb16f = false;
        if (android.os.Build.VERSION.SDK_INT >= 29) {
            long usage = android.hardware.HardwareBuffer.USAGE_GPU_SAMPLED_IMAGE
                | android.hardware.HardwareBuffer.USAGE_GPU_COLOR_OUTPUT;
            try {
                ahb10 = android.hardware.HardwareBuffer.isSupported(1920, 1080,
                    android.hardware.HardwareBuffer.RGBA_1010102, 1, usage);
            } catch (Throwable ignored) {}
            try {
                ahb16f = android.hardware.HardwareBuffer.isSupported(1920, 1080,
                    android.hardware.HardwareBuffer.RGBA_FP16, 1, usage);
            } catch (Throwable ignored) {}
        }
        int mask = EGL_CAP_PROBED;
        if (hasNoConfigContext) mask |= EGL_CAP_NO_CONFIG_CONTEXT;
        if (config10 != null) mask |= EGL_CAP_RGB10_A2;
        if (config16f != null) mask |= EGL_CAP_RGBA16F;
        if (hasGlColorspace && hasBt2020Pq) mask |= EGL_CAP_BT2020_PQ;
        if (hasGlColorspace && hasBt2020Hlg) mask |= EGL_CAP_BT2020_HLG;
        if (hasGlColorspace && hasScRgbLinear) mask |= EGL_CAP_SCRGB_LINEAR;
        if (ahb10) mask |= EGL_CAP_AHB_RGB10_A2;
        if (ahb16f) mask |= EGL_CAP_AHB_RGBA16F;
        eglHdrCaps = mask;
        Log.i("PicoHdr", String.format(java.util.Locale.ROOT,
            "eglCaps=0x%x noConfig=%b rgb10a2=%b rgba16f=%b pq=%b hlg=%b scrgb=%b ahb10=%b ahb16f=%b",
            mask, hasNoConfigContext, config10 != null, config16f != null,
            hasGlColorspace && hasBt2020Pq, hasGlColorspace && hasBt2020Hlg,
            hasGlColorspace && hasScRgbLinear, ahb10, ahb16f));
    }

    int getHdrHardwareCapsSync() {
        int cached = eglHdrCaps;
        if ((cached & EGL_CAP_PROBED) != 0) return cached;
        if (!isPicoSpaceProHardware()) {
            eglHdrCaps = EGL_CAP_PROBED;
            return EGL_CAP_PROBED;
        }
        if (!hdrProbePosted.compareAndSet(false, true)) {
            return eglHdrCaps;
        }
        final java.util.concurrent.CountDownLatch latch = new java.util.concurrent.CountDownLatch(1);
        gl.post(() -> {
            try {
                initialize();
            } catch (Exception e) {
                Log.w("PicoHdr", "EGL HDR capability probe failed", e);
            } finally {
                if ((eglHdrCaps & EGL_CAP_PROBED) == 0) {
                    eglHdrCaps |= EGL_CAP_PROBED;
                }
                latch.countDown();
            }
        });
        try { latch.await(500, java.util.concurrent.TimeUnit.MILLISECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); }
        return eglHdrCaps;
    }

    private void notifyColorInfoIfChanged(Input input) {
        if (!picoMode || input == null || input != active) return;
        if (!input.consumeColorInfoChanged()) return;
        int code = input.effectiveColorTransferCode();
        int dvMode = input.dvProfile5 ? input.dv5InputMode : 0;
        events.colorInfoChanged(input, code, input.colorSpace, input.dataSpace,
            dvMode, input.sourceTransfer, input.codecTransfer);
    }

    private void notifyCandidateColorInfoIfChanged(Input input) {
        if (!picoMode || input == null || input != candidate) return;
        if (!input.consumeColorInfoChanged()) return;
        int code = input.effectiveColorTransferCode();
        int dvMode = input.dvProfile5 ? input.dv5InputMode : 0;
        events.candidateColorInfoChanged(input, code, input.colorSpace, input.dataSpace,
            dvMode, input.sourceTransfer, input.codecTransfer);
    }
    private static String injectDefine(String source, String defineLine) {
        int nl = source.indexOf('\n');
        if (nl >= 0 && source.startsWith("#extension")) {
            return source.substring(0, nl + 1) + defineLine + "\n" + source.substring(nl + 1);
        }
        return defineLine + "\n" + source;
    }

    private String flatFragBaseSource() {
        return picoColorLutTex != 0
            ? injectDefine(flatFragSource, "#define ABPLAYER_PICO_COLOR_LUT")
            : flatFragSource;
    }

    private static double lutPqToNits(double v) {
        final double m1 = 2610.0 / 16384.0;
        final double m2 = 2523.0 / 32.0;
        final double c1 = 3424.0 / 4096.0;
        final double c2 = 2413.0 / 128.0;
        final double c3 = 2392.0 / 128.0;
        double c = Math.max(0.0, Math.min(1.0, v));
        double p = Math.pow(c, 1.0 / m2);
        double num = Math.max(p - c1, 0.0);
        if (num <= 1e-9) return 0.0;
        double den = Math.max(c2 - c3 * p, 1e-7);
        return Math.pow(num / den, 1.0 / m1) * 10000.0;
    }

    private static double lutNitsToPq(double nits) {
        final double m1 = 2610.0 / 16384.0;
        final double m2 = 2523.0 / 32.0;
        final double c1 = 3424.0 / 4096.0;
        final double c2 = 2413.0 / 128.0;
        final double c3 = 2392.0 / 128.0;
        double y = Math.max(0.0, Math.min(1.0, nits * 0.0001));
        double ym = Math.pow(y, m1);
        return Math.pow((c1 + c2 * ym) / (1.0 + c3 * ym), m2);
    }

    private static double lutBt2390Nits156(double nits) {
        if (nits <= 0.0) return 0.0;
        final double eMax = lutNitsToPq(1000.0);
        final double maxLum = lutNitsToPq(156.0) / eMax;
        final double e1 = Math.max(0.0, Math.min(1.0, lutNitsToPq(nits) / eMax));
        final double ks = 1.5 * maxLum - 0.5;
        final double e2;
        if (e1 <= ks) {
            e2 = e1;
        } else {
            double t = Math.max(0.0, Math.min(1.0, (e1 - ks) / Math.max(1.0 - ks, 1e-6)));
            double t2 = t * t;
            double t3 = t2 * t;
            e2 = (2.0 * t3 - 3.0 * t2 + 1.0) * ks
               + (t3 - 2.0 * t2 + t) * (1.0 - ks)
               + (-2.0 * t3 + 3.0 * t2) * maxLum;
        }
        return lutPqToNits(e2 * eMax);
    }

    private static double lutSrgbEotf(double c) {
        double v = Math.max(0.0, Math.min(1.0, c));
        return v <= 0.04045 ? (v / 12.92) : Math.pow((v + 0.055) / 1.055, 2.4);
    }

    private static double lutLinearToSrgb(double lin) {
        double c = Math.max(0.0, Math.min(1.0, lin));
        return c <= 0.0031308 ? (12.92 * c) : (1.055 * Math.pow(c, 1.0 / 2.4) - 0.055);
    }

    private static double lutHlgInvOetf(double v) {
        double c = Math.max(0.0, Math.min(1.0, v));
        if (c <= 0.5) return c * c / 3.0;
        return (Math.exp((c - 0.55991073) / 0.17883277) + 0.28466892) / 12.0;
    }

    private int createPicoColorLutTexture() {
        final int n = 1024;
        float[] data = new float[n * 2 * 4];
        final double invPeak = 1.0 / 156.0;
        for (int i = 0; i < n; i++) {
            double u = i / (double) (n - 1);
            // Row 0 (linear u): .r = PQ nits, .g = PQ BT.2390-10 156-nit MaxRGB gain,
            //                   .b = HLG scalar display-sRGB luma (for 1-fetch HDR sharpen), .a = HLG inv-OETF
            double pqNits = lutPqToNits(u);
            double pqGain = pqNits > 1e-9 ? (lutBt2390Nits156(pqNits) / (pqNits * 156.0)) : invPeak;
            double hlgScene = lutHlgInvOetf(u);
            double hlgScalarNits = hlgScene > 1e-9 ? (hlgScene * Math.pow(hlgScene, 0.2) * 1000.0) : 0.0;
            int r0 = i * 4;
            data[r0]     = (float) pqNits;
            data[r0 + 1] = (float) pqGain;
            data[r0 + 2] = (float) lutLinearToSrgb(lutBt2390Nits156(hlgScalarNits) * invPeak);
            data[r0 + 3] = (float) hlgScene;

            // Row 1: .r = sRGB OETF (sqrt-warped), .g = HLG BT.2390 gain (sqrt-warped),
            //        .b = lum^0.2 (sqrt-warped), .a = PQ scalar display-sRGB luma (linear u, for 1-fetch HDR sharpen)
            double lin = u * u;
            double hlgNits = lin * 1000.0;
            double hlgGain = hlgNits > 1e-9 ? (lutBt2390Nits156(hlgNits) / (hlgNits * 156.0)) : invPeak;
            double hlgOotf = lin > 1e-9 ? Math.pow(lin, 0.2) : 0.0;
            int r1 = (n + i) * 4;
            data[r1]     = (float) lutLinearToSrgb(lin);
            data[r1 + 1] = (float) hlgGain;
            data[r1 + 2] = (float) hlgOotf;
            data[r1 + 3] = (float) lutLinearToSrgb(lutBt2390Nits156(pqNits) * invPeak);
        }
        FloatBuffer buf = ByteBuffer.allocateDirect(data.length * 4)
            .order(ByteOrder.nativeOrder()).asFloatBuffer();
        buf.put(data).position(0);
        int[] tex = new int[1];
        while (glGetError() != GL_NO_ERROR) {}
        glGenTextures(1, tex, 0);
        if (tex[0] == 0) return 0;
        glActiveTexture(GL_TEXTURE7);
        glBindTexture(GL_TEXTURE_2D, tex[0]);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        GLES30.glTexImage2D(GL_TEXTURE_2D, 0, GLES30.GL_RGBA16F, n, 2, 0, GL_RGBA, GL_FLOAT, buf);
        int err = glGetError();
        glBindTexture(GL_TEXTURE_2D, 0);
        glActiveTexture(GL_TEXTURE0);
        if (err != GL_NO_ERROR) {
            glDeleteTextures(1, tex, 0);
            Log.w("PicoHdr", "Failed to build 1024x2 RGBA16F color LUT glErr=0x" + Integer.toHexString(err));
            return 0;
        }
        Log.i("PicoHdr", "Built 1024x2 RGBA16F B3110 Display P3 color LUT tex=" + tex[0]);
        return tex[0];
    }

    private FlatProgram linkFlatProgram(String fragSource) {
        int vertex = 0;
        int fragment = 0;
        try {
            vertex = shader(GL_VERTEX_SHADER, flatVertexSource);
            fragment = shader(GL_FRAGMENT_SHADER, fragSource);
            int linked = glCreateProgram();
            glAttachShader(linked, vertex);
            glAttachShader(linked, fragment);
            glLinkProgram(linked);
            int[] ok = new int[1];
            glGetProgramiv(linked, GL_LINK_STATUS, ok, 0);
            if (ok[0] == 0) {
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

    private FlatProgram ensureChromaProgram() {
        if (chromaProgram != null) return chromaProgram;
        if (chromaProgramFailed || flatFragSource == null) return null;
        try {
            current(idle);
            chromaProgram = linkFlatProgram(injectDefine(flatFragBaseSource(), "#define ABPLAYER_ENABLE_CHROMA_KEY"));
            return chromaProgram;
        } catch (RuntimeException e) {
            boolean wasNativeAlpha = (chromaMode == 3) || vfiSuppressedByNativeAlpha;
            chromaProgramFailed = true;
            chromaMode = 0;
            Log.w("VideoOutput", "Failed to compile chroma key flat shader, falling back to main shader", e);
            if (wasNativeAlpha) {
                gl.post(this::syncVfiSurfaceRoute);
            }
            events.chromaKeyFailed(e.getMessage() != null ? e.getMessage() : "chroma_shader_compile_failed", chromaConfigEpoch);
            return null;
        }
    }

    private FlatProgram ensureRvmProgram() {
        if (rvmProgram != null) return rvmProgram;
        if (rvmProgramFailed || flatFragSource == null) return null;
        try {
            current(idle);
            rvmProgram = linkFlatProgram(injectDefine(flatFragBaseSource(), "#define ABPLAYER_ENABLE_RVM"));
            return rvmProgram;
        } catch (RuntimeException e) {
            rvmProgramFailed = true;
            Log.w("VideoOutput", "Failed to compile RVM matting flat shader, disabling RVM", e);
            // Emit shader failure BEFORE disable() clears latestRvmEnabled on main thread.
            events.rvmShaderFailed(e.getMessage() != null ? e.getMessage() : "rvm_shader_compile_failed", rvmConfigEpoch);
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                rvmPipeline.disable(true, "rvm_shader_compile_failed");
                gl.post(this::syncVfiSurfaceRoute);
            }
            return null;
        }
    }

    private FlatProgram ensureSgsrProgram() {
        if (sgsrProgram != null) return sgsrProgram;
        if (!sgsrProgramAttempted && flatFragSource != null) {
            sgsrProgramAttempted = true;
            try {
                sgsrProgram = linkFlatProgram(injectDefine(flatFragBaseSource(), "#define ABPLAYER_ENABLE_INLINE_SGSR"));
            } catch (RuntimeException e) {
                Log.w("VideoOutput", "Inline SGSR shader compilation failed, falling back to main shader", e);
                sgsrProgram = null;
            }
        }
        return sgsrProgram != null ? sgsrProgram : mainProgram;
    }

    private FlatProgram ensureDv5Program() {
        if (dv5Program != null) return dv5Program;
        if (dv5ProgramFailed || flatFragSource == null) return null;
        try {
            current(idle);
            dv5Program = linkFlatProgram(injectDefine(flatFragBaseSource(), "#define ABPLAYER_ENABLE_DV5"));
            return dv5Program;
        } catch (RuntimeException e) {
            dv5ProgramFailed = true;
            Log.w("VideoOutput", "DV5 shader compilation failed; blocking DV5 output and reporting error", e);
            return null;
        }
    }

    private FlatProgram ensureDv5ChromaProgram() {
        if (dv5ChromaProgram != null) return dv5ChromaProgram;
        if (dv5ChromaProgramFailed || flatFragSource == null) {
            if (chromaMode != 0) {
                boolean wasNativeAlpha = (chromaMode == 3) || vfiSuppressedByNativeAlpha;
                chromaMode = 0;
                if (wasNativeAlpha) gl.post(this::syncVfiSurfaceRoute);
                events.chromaKeyFailed("dv5_chroma_shader_unavailable", chromaConfigEpoch);
            }
            return null;
        }
        try {
            current(idle);
            String src = injectDefine(injectDefine(flatFragBaseSource(), "#define ABPLAYER_ENABLE_CHROMA_KEY"),
                "#define ABPLAYER_ENABLE_DV5");
            dv5ChromaProgram = linkFlatProgram(src);
            return dv5ChromaProgram;
        } catch (RuntimeException e) {
            boolean wasNativeAlpha = (chromaMode == 3) || vfiSuppressedByNativeAlpha;
            dv5ChromaProgramFailed = true;
            chromaMode = 0;
            Log.w("VideoOutput", "DV5+Chroma shader compilation failed, disabling chroma key", e);
            if (wasNativeAlpha) {
                gl.post(this::syncVfiSurfaceRoute);
            }
            events.chromaKeyFailed(e.getMessage() != null ? e.getMessage() : "dv5_chroma_shader_compile_failed", chromaConfigEpoch);
            return null;
        }
    }

    private FlatProgram ensureHdrHighpProgram(boolean fastFlat) {
        if (hdrHighpProgramFailed || flatFragSource == null) return null;
        if (fastFlat) {
            if (hdrFastFlatProgram != null) return hdrFastFlatProgram;
            try {
                current(idle);
                String src = injectDefine(injectDefine(flatFragBaseSource(), "#define ABPLAYER_FAST_FLAT"),
                    "#define ABPLAYER_HDR_HIGHP_SAMPLER");
                hdrFastFlatProgram = linkFlatProgram(src);
                return hdrFastFlatProgram;
            } catch (RuntimeException e) {
                hdrHighpProgramFailed = true;
                Log.w("PicoHdr", "HDR highp fast-flat shader compilation failed, using base shader", e);
                return null;
            }
        }
        if (hdrMainProgram != null) return hdrMainProgram;
        try {
            current(idle);
            hdrMainProgram = linkFlatProgram(injectDefine(flatFragBaseSource(), "#define ABPLAYER_HDR_HIGHP_SAMPLER"));
            return hdrMainProgram;
        } catch (RuntimeException e) {
            hdrHighpProgramFailed = true;
            Log.w("PicoHdr", "HDR highp shader compilation failed, using base shader", e);
            return null;
        }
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
        // Exact integer multiple of display VSync period near ~122 ms (e.g. 11 ticks = 122.22 ms @ 90 Hz).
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
                if (vfiRing != null) {
                    vfiRing.setRequestedMode(enhancePipeline.vfiMode());
                }
                syncVfiSurfaceRoute();
                if (active != null && active.live && active.frameMs >= 0 && !isVfiRingRoutingActive() && !isMono3dVfiActive()) {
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
                mono3dVfiClockReady = false;
                if (vfiRing != null) vfiRing.setPlaybackSpeed(clamped);
            }
        });
    }

    // Published only after a display swap. Auxiliary lighting draws are not a playback route.
    private static final int DRAW_SGSR = 1, DRAW_ANIME = 2, DRAW_RCAS = 4, DRAW_VFI = 8, DRAW_SHARPEN = 16;
    private int drawSr;
    volatile int renderedEnhancement = -1;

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
                holder[0] = String.format(java.util.Locale.US,
                    "eff=%d|stepDown=%d|hold=%d|clash=%.3f|unavail=%d", eff, step, hold, clash, unavail);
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
        return window(surface, SURFACE_FMT_RGBA8, HDR_OUT_SDR);
    }

    private EGLSurface window(Surface surface, int surfaceFormat, int hdrOutputTransfer) {
        EGLConfig chosen = config;
        if (surfaceFormat == SURFACE_FMT_RGB10_A2) {
            if (!hasNoConfigContext || config10 == null) {
                throw new IllegalStateException("EGL RGB10_A2 config unavailable");
            }
            chosen = config10;
        } else if (surfaceFormat == SURFACE_FMT_RGBA16F) {
            if (!hasNoConfigContext || config16f == null) {
                throw new IllegalStateException("EGL RGBA16F config unavailable");
            }
            chosen = config16f;
        }
        int[] attribs;
        if (hdrOutputTransfer == HDR_OUT_PQ) {
            if (!hasGlColorspace || !hasBt2020Pq) {
                throw new IllegalStateException("EGL BT.2020 PQ colorspace unavailable");
            }
            attribs = new int[] { EGL_GL_COLORSPACE_KHR, EGL_GL_COLORSPACE_BT2020_PQ_EXT, EGL_NONE };
        } else if (hdrOutputTransfer == HDR_OUT_HLG) {
            if (!hasGlColorspace || !hasBt2020Hlg) {
                throw new IllegalStateException("EGL BT.2020 HLG colorspace unavailable");
            }
            attribs = new int[] { EGL_GL_COLORSPACE_KHR, EGL_GL_COLORSPACE_BT2020_HLG_EXT, EGL_NONE };
        } else {
            // HDR_OUT_SDR and HDR_OUT_DISPLAY_P3 use EGL_NONE (avoiding B3110 RGB BT2020_PQ EOTF bypass).
            attribs = new int[] { EGL_NONE };
        }
        EGLSurface result = eglCreateWindowSurface(display, chosen, surface, attribs, 0);
        check(result != EGL_NO_SURFACE, "window fmt=" + surfaceFormat + " hdr=" + hdrOutputTransfer);
        try {
            current(result);
            eglSwapInterval(display, 0);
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
        bind(surface, spherical, 0, 0, 0, SURFACE_FMT_RGBA8, HDR_OUT_SDR);
    }
    void bind(Surface surface, boolean spherical, int layerId, int expectedWidth, int expectedHeight) {
        bind(surface, spherical, layerId, expectedWidth, expectedHeight, SURFACE_FMT_RGBA8, HDR_OUT_SDR);
    }
    void bind(Surface surface, boolean spherical, int layerId, int expectedWidth, int expectedHeight,
              int surfaceFormat, int hdrOutputTransfer) {
        final int safeFmt = (surfaceFormat >= SURFACE_FMT_RGBA8 && surfaceFormat <= SURFACE_FMT_RGBA16F)
            ? surfaceFormat : SURFACE_FMT_RGBA8;
        final int safeHdr = (hdrOutputTransfer >= HDR_OUT_SDR && hdrOutputTransfer <= HDR_OUT_DISPLAY_P3)
            ? hdrOutputTransfer : HDR_OUT_SDR;
        gl.post(() -> {
            int index = spherical ? 1 : 0;
            if (layerId > 0 && requestedPicoSurface(spherical) != layerId) return;
            try {
                int prevFlatHdr = flatHdrOutputTransfer;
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
                if (layerId > 0) depthPipeline.setPicoMode(picoGpuDepth);
                if (spherical) {
                    if (surface != null) {
                        pano = window(surface, safeFmt, safeHdr);
                        panoWidth = dimension(pano, EGL_WIDTH);
                        panoHeight = dimension(pano, EGL_HEIGHT);
                        panoSurfaceFormat = safeFmt;
                        panoHdrOutputTransfer = safeHdr;
                    }
                } else {
                    flatLastDrawnMonoHalf = false;
                    if (surface != null) {
                        flat = window(surface, safeFmt, safeHdr);
                        flatWidth = dimension(flat, EGL_WIDTH);
                        flatHeight = dimension(flat, EGL_HEIGHT);
                        flatSurfaceFormat = safeFmt;
                        flatHdrOutputTransfer = safeHdr;
                        Log.i("VideoOutput", "Bound flat surface: " + flatWidth + "x" + flatHeight
                            + " fmt=" + safeFmt + " hdr=" + safeHdr);
                    }
                    if (prevFlatHdr != flatHdrOutputTransfer) {
                        activeVfiSynthesizedTex = 0;
                        mono3dVfiClockReady = false;
                        lastVfiSlotHdrTransfer = -1;
                        lastMono3dVfiHdrTransfer = -1;
                        if (isVfiRingRoutingActive() && vfiRing != null) {
                            activeVfiKeyframeSlot = vfiRing.latestReadySlot();
                        }
                        if (enhancePipeline != null) enhancePipeline.resetAllState();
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
                    Log.i("VideoOutput", "PICO EGL id=" + layerId + " " + w + "x" + h
                        + " pano=" + spherical + " fmt=" + safeFmt + " hdr=" + safeHdr);
                    events.picoSurfaceState(layerId, 0);
                    if (!spherical) schedulePicoDepthPrecompile();
                }
                boolean switchedOnBind = false;
                if (candidate != null) {
                    try { switchedOnBind = switchIfAligned(); }
                    catch (RuntimeException e) { error(candidate, e); }
                }
                if (!switchedOnBind) drawActive();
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
        if (index == 0) { flat = EGL_NO_SURFACE; flatWidth = flatHeight = 0; flatSurfaceFormat = SURFACE_FMT_RGBA8; flatHdrOutputTransfer = HDR_OUT_SDR; }
        else { pano = EGL_NO_SURFACE; panoWidth = panoHeight = 0; panoSurfaceFormat = SURFACE_FMT_RGBA8; panoHdrOutputTransfer = HDR_OUT_SDR; }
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
            // Clear cached VFI/prepass textures whose transfer domain depended on direct HDR vs SDR eye-buffer target,
            // while keeping the latest VFI OES keyframe alive so paused Quad <-> Scene transitions never regress to stale SurfaceTexture frames.
            activeVfiSynthesizedTex = 0;
            mono3dVfiClockReady = false;
            lastVfiSlotHdrTransfer = -1;
            lastMono3dVfiHdrTransfer = -1;
            if ((isVfiRingRoutingActive() || isRvmRingRoutingActive()) && vfiRing != null) {
                if (activeVfiKeyframeSlot == null || activeVfiKeyframeSlot.state != VfiFrameRing.SLOT_READY) {
                    activeVfiKeyframeSlot = vfiRing.latestReadySlot();
                    if (activeVfiKeyframeSlot != null) {
                        activeVfiDisplayMediaMs = activeVfiKeyframeSlot.mediaMs;
                    }
                }
            } else {
                activeVfiKeyframeSlot = null;
            }
            if (enhancePipeline != null) enhancePipeline.resetAllState();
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
            cancelFp16FallbackRetry();
            picoPanoramaVersion = version;
            panoMode = true;
            outputGeneration++;
            disableMono2Stereo(true, true);
            if (syncActive) exitSyncImmediate(true);
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                if (projection == 2 || !rvmPipeline.isVr180Enabled()) {
                    rvmPipeline.disable(true, "projection_unsupported");
                } else if (active != null) {
                    rvmPipeline.onDiscontinuity(outputGeneration, active.content + "|" + active.session,
                        projection, active.layout, active.width, active.height);
                }
                syncVfiSurfaceRoute();
            }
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
                cancelFp16FallbackRetry();
                picoPanoramaVersion = 0;
                outputGeneration++;
            }
            panoMode=spherical; flatEnabled=enabled;
            if (spherical) {
                disableMono2Stereo(true, true);
                if (syncActive) exitSyncImmediate(true);
            }
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                if (projection == 2 || (spherical && !rvmPipeline.isVr180Enabled())) {
                    rvmPipeline.disable(true, "projection_unsupported");
                } else if (active != null) {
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
            mono3dVfiClockReady = false;
            lastVfiSlotHdrTransfer = -1;
            lastMono3dVfiHdrTransfer = -1;
            if (enhancePipeline != null) enhancePipeline.resetAllState();
            if (mono2Stereo != null && mono2Stereo.isActiveOrStarting()) {
                mono2Stereo.onSeek();
            }
            if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                depthPipeline.onDiscontinuity(outputGeneration);
                scheduleDepthPumpIfNeeded();
            }
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                if (active != null) {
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
                mono3dVfiClockReady = false;
                if (vfiRing != null) vfiRing.resetClock();
                if (isVfiRingRoutingActive() || isRvmRingRoutingActive() || isMono3dVfiActive()) {
                    scheduleVfiVsync();
                } else if (syncActive) {
                    scheduleHeldPresent();
                } else if (active != null && active.live && active.awaitingSurfaceTextureSeq >= 0L && !isMono2StereoBusy()) {
                    scheduleSurfaceRestoreTimeout(active, active.surfaceRestoreEpoch);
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
                    disarmSurfaceTextureRestoreWait(owner);
                    events.swapVideoSurface(owner, surface, true);
                } else if (owner.surface != null && owner.surface.isValid()) {
                    armSurfaceTextureRestoreWait(owner);
                    events.swapVideoSurface(owner, owner.surface, false);
                } else {
                    events.failed(owner, "SURFACE_SWAP_INVALID");
                }
            }
            @Override public void onDv5InputDetected(Input owner, int dv5Mode, int imageDataSpace) {
                if (owner == null || !owner.live || owner != active || owner == pendingPicoSwitch || !picoMode) return;
                owner.dv5StaticRestoreEnabled = picoDv5StaticRestoreAllowed;
                if (!owner.dv5Allowed || !owner.dv5StaticRestoreEnabled) return;
                owner.dataSpace = imageDataSpace;
                owner.dvProfile5 = true;
                owner.dv5InputMode = dv5Mode;
                owner.hdrTransfer = 1;
                notifyColorInfoIfChanged(owner);
                disableActive3DForDv5(owner);
                syncVfiSurfaceRoute();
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
                if (picoMode && owner.dvProfile5) {
                    // Non-DV5 SBS output resumed (DV5 frames are intercepted atomically at NPU input before submission).
                    owner.dvProfile5 = false;
                    owner.dv5RestoreBlocked = false;
                    owner.dv5FailureReported = false;
                }
                notifyColorInfoIfChanged(owner);
                if (isMono3dVfiActive() && mono2Stereo != null && enhancePipeline != null) {
                    current(idle);
                    long ptsUs = (mediaMs >= 0L ? mediaMs : Math.max(0L, owner.frameMs)) * 1000L;
                    int hdr = mono2Stereo.resolveHdrTransfer(owner.hdrTransfer);
                    if (lastMono3dVfiHdrTransfer >= 0 && hdr != lastMono3dVfiHdrTransfer) {
                        activeVfiSynthesizedTex = 0;
                        enhancePipeline.resetAllState();
                    }
                    lastMono3dVfiHdrTransfer = hdr;
                    boolean preserveHdr = vfiShouldPreserveHdr(owner, hdr);
                    if (enhancePipeline.ingestExternalStereoOes(
                            mono2Stereo.sbsTextureId(), mono2Stereo.sbsMatrix(), preserveHdr ? 0 : hdr,
                            mono2Stereo.sbsWidth(), mono2Stereo.sbsHeight(), ptsUs, owner.frameSeq, nowNs, preserveHdr)) {
                        double off = (double) nowNs - (double) ptsUs * 1000.0;
                        if (!mono3dVfiClockReady || Math.abs(off - mono3dVfiClockOffsetNs) > 220_000_000.0) {
                            mono3dVfiClockOffsetNs = off;
                            mono3dVfiClockReady = true;
                        } else {
                            mono3dVfiClockOffsetNs += (off - mono3dVfiClockOffsetNs) * 0.06;
                        }
                        if (syncPlaying) {
                            scheduleVfiVsync();
                            return;
                        }
                    }
                }
                if (!syncPlaying) {
                    activeVfiSynthesizedTex = 0;
                }
                drawActive(true);
            }
            @Override public void onPlanRebuildRequested(Input owner) {
                if (owner != null && owner == active && owner.live) {
                    onActiveSizeChanged();
                }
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
        teardownVfiSurfaceRoute(true);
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
                    if (active != null && active.dvProfile5) {
                        disableMono2Stereo(true, true);
                        if (depthPipeline != null && depthPipeline.isActiveOrExiting()) depthPipeline.disable(true);
                        if (syncActive) exitSyncImmediate(true);
                        depthOwner = null;
                        events.depthStateChanged(active, "error", "None", "None", "dv5_unsupported");
                        return;
                    }
                    if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                        rvmPipeline.disable(true, "on_device_3d");
                        rvmOwner = null;
                    }
                    depthOwner = active;
                    pendingMonoFallbackStrength = strength;
                    pendingMonoFallbackConvergence = convergence;
                    PicoMono2StereoPipeline m2s = preferPicoMono2Stereo ? ensureMono2Stereo() : null;
                    if (m2s != null && active != null && active.live && m2s.canAttempt(active)) {
                        // Restore owner SurfaceTexture on main thread BEFORE closing VFI's ImageReader,
                        // so MediaCodec keeps decoding onto a valid Surface while Mono2Stereo initializes asynchronously.
                        teardownVfiSurfaceRoute(true);
                        if (depthPipeline != null && depthPipeline.isActiveOrExiting()) {
                            depthPipeline.disable(true);
                        }
                        if (syncActive) exitSyncImmediate(true);
                        mono2StereoConvergence = clampMonoConvergence(convergence);
                        mono2StereoWantFallback = true;
                        if (m2s.enable(active, strength)) {
                            return;
                        }
                        mono2StereoWantFallback = false;
                        syncVfiSurfaceRoute();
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
                    syncVfiSurfaceRoute();
                    if ((wasMono || immediateDone) && !stateDrew && !syncActive && !isVfiRingRoutingActive()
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
    void setPicoMono2StereoEnabled(boolean enabled) {
        gl.post(() -> {
            if (preferPicoMono2Stereo == enabled) return;
            preferPicoMono2Stereo = enabled;
            Log.i("VideoOutput", "PICO 3D engine preference -> " + (enabled ? "PicoMono2Stereo" : "ZipDepth"));
            if (active == null || !active.live || active.dvProfile5 || depthOwner != active) {
                return;
            }
            boolean monoActive = isMono2StereoBusy();
            boolean zipActive = depthPipeline != null && depthPipeline.isEnabled();
            if (!monoActive && !zipActive) return;
            try {
                initialize();
                current(idle);
                if (!enabled && monoActive) {
                    cancelVfiCallbacks();
                    activeVfiSynthesizedTex = 0;
                    mono3dVfiClockReady = false;
                    disableMono2Stereo(true, false);
                    enableZipDepthLocked(pendingMonoFallbackStrength, pendingMonoFallbackConvergence);
                } else if (enabled && zipActive && !monoActive) {
                    PicoMono2StereoPipeline m2s = ensureMono2Stereo();
                    if (m2s != null && m2s.canAttempt(active)) {
                        teardownVfiSurfaceRoute(true);
                        depthPipeline.disable(true);
                        if (syncActive) exitSyncImmediate(true);
                        cancelVfiCallbacks();
                        activeVfiSynthesizedTex = 0;
                        mono3dVfiClockReady = false;
                        mono2StereoConvergence = clampMonoConvergence(pendingMonoFallbackConvergence);
                        mono2StereoWantFallback = true;
                        if (!m2s.enable(active, pendingMonoFallbackStrength)) {
                            mono2StereoWantFallback = false;
                            enableZipDepthLocked(pendingMonoFallbackStrength, pendingMonoFallbackConvergence);
                        }
                    }
                }
            } catch (Exception e) {
                error(active, e);
            }
        });
    }
    void setPicoMono2StereoExtreme(boolean enabled) {
        gl.post(() -> {
            if (mono2Stereo != null && depthOwner != null && depthOwner == active && active.live) {
                mono2Stereo.setExtreme(enabled && preferPicoMono2Stereo && !active.dvProfile5);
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
            boolean vfiStreamChanged = (active != vfiBreakerOwner
                || active.width != vfiBreakerW
                || active.height != vfiBreakerH);
            if (vfiStreamChanged) {
                vfiBreakerOwner = active;
                vfiBreakerW = active.width;
                vfiBreakerH = active.height;
                if (vfiRing != null) vfiRing.resetBudgetBreaker();
            }
            if (mono2Stereo != null && mono2Stereo.isActiveOrStarting() && !mono2Stereo.matchesSize(active)) {
                current(idle);
                if (preferPicoMono2Stereo && mono2Stereo.canAttempt(active)) {
                    mono2StereoWantFallback = true;
                    if (!mono2Stereo.enable(active, pendingMonoFallbackStrength)) {
                        mono2StereoWantFallback = false;
                        disableMono2Stereo(true, false);
                        enableZipDepthLocked(pendingMonoFallbackStrength, pendingMonoFallbackConvergence);
                    }
                } else {
                    disableMono2Stereo(true, false);
                    enableZipDepthLocked(pendingMonoFallbackStrength, pendingMonoFallbackConvergence);
                }
            }
            syncVfiSurfaceRoute();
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
        boolean wantFp16PanoAhb = isPicoSpaceProHardware() && !fp16PanoAhbFailed
                && picoPanoramaVersion != 0 && input != null && input.dvProfile5
                && hasNoConfigContext && config16f != null && (eglHdrCaps & EGL_CAP_AHB_RGBA16F) != 0
                && android.os.Build.VERSION.SDK_INT >= 33;
        int targetFmtCode = wantFp16PanoAhb ? SURFACE_FMT_RGBA16F : SURFACE_FMT_RGBA8;
        if (light != EGL_NO_SURFACE && lighting != null && lighting.width == targetW && lighting.height == targetH
                && lighting.maxImages == targetMax && lighting.formatCode == targetFmtCode) {
            return false;
        }
        dropWindow(light);
        light = EGL_NO_SURFACE;
        lightSurfaceFormat = SURFACE_FMT_RGBA8;
        lightHdrOutputTransfer = HDR_OUT_SDR;
        if (lighting != null) lighting.close();
        lighting = null;
        try {
            if (wantFp16PanoAhb) {
                try {
                    android.media.ImageReader fp16Reader = bridge.createHdrImageReader(
                        targetW, targetH, targetMax, SURFACE_FMT_RGBA16F, 0);
                    if (fp16Reader != null) {
                        lighting = new HardwareFrames(bridge, gl, targetW, targetH, targetMax,
                            SURFACE_FMT_RGBA16F, 0, fp16Reader);
                        light = window(lighting.surface(), SURFACE_FMT_RGBA16F, HDR_OUT_SDR);
                        lightSurfaceFormat = SURFACE_FMT_RGBA16F;
                        lightHdrOutputTransfer = HDR_OUT_SDR;
                        if (dimension(light, EGL_WIDTH) != targetW || dimension(light, EGL_HEIGHT) != targetH) {
                            throw new IllegalStateException("wrong FP16 AHB EGL dimensions");
                        }
                        return true;
                    }
                    fp16PanoAhbFailed = true;
                } catch (RuntimeException | OutOfMemoryError fp16Failure) {
                    fp16PanoAhbFailed = true;
                    Log.w("PicoHdr", "FP16 panorama AHB unavailable, latching RGBA8 fallback", fp16Failure);
                    dropWindow(light);
                    light = EGL_NO_SURFACE;
                    lightSurfaceFormat = SURFACE_FMT_RGBA8;
                    if (lighting != null) { lighting.close(); lighting = null; }
                }
            }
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
            if (safeMode != 0 && (chromaProgramFailed || (active != null && active.dvProfile5 && dv5ChromaProgramFailed))) {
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
            if (chromaMode != safeMode) Log.i("ABPEnhance", "chromaMode=" + safeMode);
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
    void setRvmMattingConfig(boolean enabled, boolean immediateExit, float threshold, float edgeSoftness, float foregroundBoost,
                             boolean vr180PopOut, String modelUrl, String modelSha256, int requestEpoch) {
        gl.post(() -> {
            rvmConfigEpoch = requestEpoch;
            try {
                initialize();
                current(idle);
                if (rvmPipeline == null) {
                    if (enabled && isPicoSpaceProHardware()) {
                        rvmPipeline = new NativeRvmPipeline(context, isEs3, quad, hdrSource,
                            (state, tier, progress, backend, inferMs, audioDelayMs, detail) ->
                                events.rvmStateChanged(rvmConfigEpoch, state, tier, progress, backend, inferMs, audioDelayMs, detail),
                            rvmWakeupBridge);
                    } else {
                        if (enabled) events.rvmStateChanged(requestEpoch, "error", 0, 0f, "None", 0f, 0, "pico_only");
                        else events.rvmStateChanged(requestEpoch, "off", 0, 0f, "None", 0f, 0, "pico_only");
                        return;
                    }
                }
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
                        return;
                    }
                    if (!isPicoSpaceProHardware()) {
                        rvmPipeline.disable(true, "pico_only");
                        return;
                    }
                    if (projection == 2 || (projection == 1 && !vr180PopOut)) {
                        rvmPipeline.disable(true, "projection_unsupported");
                        return;
                    }
                    if (active != null && active.dvProfile5) {
                        rvmPipeline.disable(true, "dv5_unsupported");
                        rvmOwner = null;
                        events.rvmStateChanged(requestEpoch, "error", 0, 0f, "None", 0f, 0, "dv5_unsupported");
                        return;
                    }
                    // Bidirectional mutual exclusion (defense-in-depth on GL thread)
                    if (chromaMode != 0) chromaMode = 0;
                    if (isMono2StereoBusy()) disableMono2Stereo(true, true);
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
        if (pendingPicoSwitch != null && pendingPicoSwitch == active) return;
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
            if (pendingPicoSwitch != null && pendingPicoSwitch == active) {
                // Pause RVM pumping and candidate submission while an async AHB track switch is unconfirmed,
                // and keep stall deadlines anchored so up to ~2.3s of AHB confirmation wait never trips timeout.
                rvmPipeline.reanchorStallTimers();
                scheduleRvmPumpIfNeeded();
                return;
            }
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
                // Ensure paused playback immediately submits the current frame once LiteRT becomes ready
                // or after a paused format discontinuity / coarse-keyframe seek timeout.
                resubmitPausedFrameToRvmIfNeeded();
            }
            if (vfiRing != null && vfiRing.isMattingHoldActive()) {
                vfiRing.setMattingHold(true, rvmPipeline.recommendedDelayNs());
            } else if (rvmPipeline.isActiveOrExiting() && !isRvmRingRoutingActive()) {
                syncVfiSurfaceRoute();
            }
            if (redraw && active != null && active.live && active.frameMs >= 0) {
                if (isRvmRingRoutingActive() && syncPlaying) {
                    // During active ring playback, let onVfiVsync present on-cadence so mask
                    // completions never trigger off-VSync duplicate swaps or race slot retirement.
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
    void setPicoSdrColorCalibration(boolean enabled) {
        gl.post(() -> {
            if (picoSdrColorCalibration == enabled) return;
            picoSdrColorCalibration = enabled;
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
                    if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                        if (projection == 2 || (projection == 1 && !rvmPipeline.isVr180Enabled())) {
                            rvmPipeline.disable(true, "projection_unsupported");
                            rvmOwner = null;
                        } else if (active != null) {
                            rvmPipeline.onDiscontinuity(outputGeneration, active.content + "|" + active.session,
                                projection, active.layout, active.width, active.height);
                        }
                        syncVfiSurfaceRoute();
                    }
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
                input.dv5Allowed = isPicoSpaceProHardware();
                input.dv5StaticRestoreEnabled = picoDv5StaticRestoreAllowed;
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
                    disableMono2Stereo(false, false);
                    active=input; transitionNs=0; unfolding=false; foldingStart=0; outputGeneration++;
                    if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                        rvmOwner = input;
                        rvmPipeline.onDiscontinuity(outputGeneration, input.content + "|" + input.session,
                            projection, input.layout, input.width, input.height);
                    }
                }
                events.inputReady(input,input.surface);
                if (primary) syncVfiSurfaceRoute();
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
            if (picoMode) {
                boolean wasDv5 = input.dvProfile5;
                input.dv5StaticRestoreEnabled = picoDv5StaticRestoreAllowed;
                input.updateTransfer();
                notifyColorInfoIfChanged(input);
                if (!wasDv5 && input.dvProfile5 && input == active && input != pendingPicoSwitch) {
                    disableActive3DForDv5(input);
                    syncVfiSurfaceRoute();
                }
            }
            long frameNowNs = System.nanoTime();
            if (!input.consumeCurrentFrame(mediaMs, frameNowNs, generation)) {
                input.staleSurfaceFrame = true;
                return;
            }
            input.surfaceTextureSeq++;
            if (input.awaitingSurfaceTextureSeq >= 0L && input.surfaceTextureSeq > input.awaitingSurfaceTextureSeq) {
                disarmSurfaceTextureRestoreWait(input);
            }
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
            if (input == active && input != pendingPicoSwitch && rvmPipeline != null && rvmPipeline.isActiveOrExiting() && !isRvmRingRoutingActive()) {
                if (!input.isAwaitingSeekFrame(frameNowNs)) {
                    current(idle);
                    rvmPipeline.onFrameArrived(input.texture, input.matrix, input.hdrTransfer,
                        input.width, input.height, input.layout, projection,
                        input.frameSeq, mediaMs, outputGeneration, input.content + "|" + input.session);
                    scheduleRvmPumpIfNeeded();
                }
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
            disableMono2Stereo(false, false);
            pendingPicoSwitch = null; pendingPicoSwitchPrevious = null;
            active=input; candidate=null; transitionNs=0; unfolding=false; foldingStart=0; outputGeneration++;
            lastVfiSlotHdrTransfer = -1;
            lastMono3dVfiHdrTransfer = -1;
            if (active != null) {
                active.dv5StaticRestoreEnabled = picoDv5StaticRestoreAllowed;
                if (picoMode) active.reclassifyCurrentTransfer();
                active.resetReportedColor();
                notifyColorInfoIfChanged(active);
            }
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                if (active != null && active.dvProfile5) {
                    rvmPipeline.disable(true, "dv5_unsupported");
                    rvmOwner = null;
                } else if (input != null) {
                    rvmOwner = input;
                    rvmPipeline.onDiscontinuity(outputGeneration, input.content + "|" + input.session,
                        projection, input.layout, input.width, input.height);
                }
            }
            syncVfiSurfaceRoute();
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
        next.dv5StaticRestoreEnabled = picoDv5StaticRestoreAllowed;
        if (picoMode) next.reclassifyCurrentTransfer();
        if (next.dv5RestoreBlocked) return false;
        // Verify a real commit target exists and matches transfer BEFORE mutating outputGeneration / active 3D / VFI.
        // Snapshot requestedPicoSurface() ONCE and pass into present() to eliminate TOCTOU races between check and swap.
        boolean sphericalTarget = picoPanoramaVersion != 0 || (panoMode && pano != EGL_NO_SURFACE);
        EGLSurface compTarget = sphericalTarget ? pano : flat;
        int lockedRequestedLayer = picoMode ? requestedPicoSurface(sphericalTarget) : 0;
        boolean wouldDrawCompositor = picoPanoramaVersion == 0 && compTarget != EGL_NO_SURFACE && (sphericalTarget || flatEnabled);
        if (wouldDrawCompositor && picoMode && picoLayer[sphericalTarget ? 1 : 0] != lockedRequestedLayer)
            wouldDrawCompositor = false;
        boolean wouldDrawUnityRgb = picoPanoramaVersion != 0 || (!sphericalTarget && (unityRgbEnabled || (picoMeshOutput && !panoMode)));
        boolean wouldDrawScene = picoSceneVideo && !sphericalTarget && !panoMode && (wouldDrawCompositor || picoMeshOutput);
        if (wouldDrawScene) {
            wouldDrawCompositor = false;
            wouldDrawUnityRgb = true;
        }
        if (!wouldDrawCompositor && !wouldDrawUnityRgb) {
            notifyCandidateColorInfoIfChanged(next);
            return false;
        }
        if (wouldDrawCompositor) {
            int targetHdr = sphericalTarget ? panoHdrOutputTransfer : flatHdrOutputTransfer;
            if (targetHdr > 0 && !surfaceMatchesHdrOutput(targetHdr, next)) {
                notifyCandidateColorInfoIfChanged(next);
                return false;
            }
        }
        unfolding=active.layout==0 && next.layout!=0;
        transitionStart=System.nanoTime(); transitionNs=requestedTransitionNs;
        // Publish identity only after the new texture AND its packing have been swapped successfully.
        // Do NOT flush the RVM ring, invalidate outputGeneration, or destroy prevActive's RVM pipeline
        // before present() succeeds (and on async AHB publish, defer irreversible teardown until acknowledgePicoSwitch()).
        int prevOutputGen = outputGeneration;
        outputGeneration++;
        disableMono2Stereo(true, true);
        if (syncActive) flushSyncQueues(true);
        boolean preserveRvmUntilCommit = rvmPipeline != null && rvmPipeline.isActiveOrExiting();
        if (!preserveRvmUntilCommit) {
            if (vfiRing != null) vfiRing.flushFrames();
            activeVfiKeyframeSlot = null;
            activeVfiDisplayMediaMs = -1L;
        }
        activeVfiSynthesizedTex = 0;
        activeVfiSynthesizedTransfer = -1;
        lastVfiLightSeq = -1L;
        lastVfiSlotHdrTransfer = -1;
        lastMono3dVfiHdrTransfer = -1;
        vfiHasPresentedFrame = false;
        Input prevActive = active;
        boolean presentedOk = false;
        try {
            presentedOk = present(next, true, true, lockedRequestedLayer);
        } finally {
            if (!presentedOk && preserveRvmUntilCommit) {
                outputGeneration = prevOutputGen;
            }
        }
        if (!presentedOk) {
            return false;
        }
        foldingStart=0;
        forceCommitPending=false;
        if (pendingPicoSwitch == next) {
            pendingPicoSwitchPrevious = prevActive;
            pendingPicoSwitchPrevGen = preserveRvmUntilCommit ? prevOutputGen : -1;
        } else {
            pendingPicoSwitchPrevious = null;
            pendingPicoSwitchPrevGen = -1;
            if (preserveRvmUntilCommit) {
                if (vfiRing != null) vfiRing.flushFrames();
                activeVfiKeyframeSlot = null;
                activeVfiDisplayMediaMs = -1L;
            }
        }
        active=next; candidate=null;
        if (pendingPicoSwitch != next) {
            applyRvmTrackTransition(active);
        }
        if (active != null) { active.resetReportedColor(); notifyColorInfoIfChanged(active); }
        syncVfiSurfaceRoute();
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
    private void resetRvmPresentTracking() {
        lastRvmPresentedSlotSeq = -1L;
        lastRvmPresentedMaskTex = 0;
        lastRvmPresentedMix = -1f;
    }
    private boolean present(Input input, boolean switched) { return present(input, switched, true, -1); }
    private boolean present(Input input, boolean switched, boolean updateLighting) { return present(input, switched, updateLighting, -1); }
    private boolean present(Input input, boolean switched, boolean updateLighting, int expectedRequestedLayer) {
        if (input == null || input.dv5RestoreBlocked) {
            lastDrawAborted = true;
            return false;
        }
        final int panoramaVersion = picoPanoramaVersion;
        boolean spherical = panoramaVersion != 0 || (panoMode && pano != EGL_NO_SURFACE);
        EGLSurface target = spherical ? pano : flat;
        boolean drawCompositor = panoramaVersion == 0 && target != EGL_NO_SURFACE && (spherical || flatEnabled);
        int reqLayer = expectedRequestedLayer >= 0 ? expectedRequestedLayer : (picoMode ? requestedPicoSurface(spherical) : 0);
        if (drawCompositor && picoMode && picoLayer[spherical ? 1 : 0] != reqLayer)
            drawCompositor = false;
        boolean drawUnityRgb = panoramaVersion != 0 || (!spherical && (unityRgbEnabled || (picoMeshOutput && !panoMode)));
        if (!drawCompositor && !drawUnityRgb) return false;
        if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
        HeldFrames.Slot flatHeldSlot = null;
        long picoFlatSwapNs = 0L;
        boolean ringSwapped = vfiSwappedOwner == input && vfiSwappedSurface != null && !isMono2StereoRendering(input);
        if (ringSwapped && activeVfiSynthesizedTex == 0
                && (activeVfiKeyframeSlot == null || activeVfiKeyframeSlot.state != VfiFrameRing.SLOT_READY)) {
            // While the decoder is swapped onto vfiRing's ImageReader, input.texture is frozen at
            // the pre-swap frame. Never fall back to input.texture; salvage a ready ring slot only
            // while paused, otherwise skip this swap until onVfiVsync selects a live SLOT_READY frame.
            if (!syncPlaying && vfiRing != null) {
                VfiFrameRing.Slot fallback = vfiRing.latestReadySlot();
                if (fallback != null && fallback.state == VfiFrameRing.SLOT_READY) {
                    activeVfiKeyframeSlot = fallback;
                    activeVfiDisplayMediaMs = fallback.mediaMs;
                }
            }
            if (activeVfiKeyframeSlot == null || activeVfiKeyframeSlot.state != VfiFrameRing.SLOT_READY) {
                return false;
            }
        }
        if (ringSwapped && isRvmRingRoutingActive() && syncPlaying && rvmPipeline != null
                && rvmPipeline.shouldHoldForInitialEpochMask(outputGeneration, System.nanoTime())) {
            return false;
        }
        boolean rvmDriving = isRvmRingRoutingActive() && input == active
            && activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY;
        boolean vfiDriving = ((isVfiRingRoutingActive() || isMono3dVfiActive()) && input == active && !spherical
            && (activeVfiSynthesizedTex != 0 || (activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY))) || rvmDriving;
        if (!vfiDriving && !(!spherical && isMono2StereoRendering(input))
                && (input.staleSurfaceFrame || (rvmPipeline != null && rvmPipeline.isActiveOrExiting()
                && input.isAwaitingSeekFrame(System.nanoTime())))) return false;
        if (input.awaitingSurfaceTextureSeq >= 0L && input.surfaceTextureSeq <= input.awaitingSurfaceTextureSeq
                && !vfiDriving && !(!spherical && isMono2StereoRendering(input))) {
            return false;
        }
        if (vfiDriving && !isMono2StereoRendering(input) && input.layout == 0 && depthPipeline != null && depthPipeline.isActiveOrExiting()) {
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
        // An opaque VR projection can hide an otherwise healthy underlay.
        // Draw the movie into the scene's own eye pass. Keep the window warm
        // for passthrough, and preserve the same decoder, held slot and depth.
        final boolean mono3d = !spherical && isMono2StereoRendering(input);
        final boolean scene = picoSceneVideo && !spherical && !panoMode &&
                (drawCompositor || picoMeshOutput);
        final boolean sceneZipDepth = scene && !mono3d && input.layout == 0 && projection == 0 &&
                depthPipeline != null && depthPipeline.isRenderingActive() &&
                ((flatHeldSlot != null && flatHeldSlot.yTex != 0 && flatHeldSlot.uvTex != 0) || (vfiDriving && activeVfiSynthesizedTex != 0));
        final boolean sceneStereo = sceneZipDepth || (scene && mono3d && input.layout == 0 && projection == 0);
        if (scene) {
            drawCompositor = false;
            drawUnityRgb = true;
        }
        if (drawCompositor) {
            int w = spherical ? panoWidth : flatWidth, h = spherical ? panoHeight : flatHeight;
            int index = spherical ? 1 : 0;
            int targetHdr = spherical ? panoHdrOutputTransfer : flatHdrOutputTransfer;
            boolean hdrSurfaceMismatch;
            if (vfiDriving && !spherical) {
                int sampledVfiTransfer = activeVfiSynthesizedTex != 0
                    ? activeVfiSynthesizedTransfer
                    : (activeVfiKeyframeSlot != null ? activeVfiKeyframeSlot.hdrTransfer : input.hdrTransfer);
                hdrSurfaceMismatch = targetHdr > 0 && !surfaceMatchesHdrTransfer(targetHdr, sampledVfiTransfer, false);
            } else {
                hdrSurfaceMismatch = targetHdr > 0 && !surfaceMatchesHdrOutput(targetHdr, input);
            }
            if (hdrSurfaceMismatch) {
                return false;
            }
            // Do not split a 2D frame in half, even during a stereo track switch.
            boolean shared = picoLayer[index] != 0 && input.layout == 0 && (spherical || (!syncActive && !mono3d));
            boolean drewMonoHalf;
            long swapStartNs;
            try {
                drewMonoHalf = draw(input, target, w, h, index, switched, flatHeldSlot, shared);
                if (lastDrawAborted) return false;
                if (frameListener != null) frameListener.onFrame(input, drewMonoHalf ? (w / 2) : w, h, switched, shared);
                swapStartNs = System.nanoTime();
                check(eglSwapBuffers(display, target), "compositor swap");
                renderedEnhancement = drawSr | ((vfiDriving && !rvmDriving) ? DRAW_VFI : 0);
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
            if (picoMode) input.recordSwap(picoLayer[index], packing, drewMonoHalf ? (w / 2) : w, h, spherical, nowNs, nowNs - swapStartNs,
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
            long presentedMs = vfiDriving && activeVfiDisplayMediaMs >= 0L
                ? activeVfiDisplayMediaMs
                : ((flatHeldSlot != null && flatHeldSlot.mediaMs >= 0L) ? flatHeldSlot.mediaMs : input.frameMs);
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
            boolean lightingBegun = false;
            boolean swapped = false;
            try {
                recreateLightingSurfaceIfNeeded(input,sceneStereo);
                boolean unityOnly = !drawCompositor;
                // In frame-synced 3D the decoder can be several frames ahead of
                // the display. Sample the same Y/UV slot that just reached EGL,
                // including its timestamps. Full RGB depth input stays live.
                HeldFrames.Slot displayed = picoMode && (scene || (!unityOnly && !unityRgbHighRes)) && !spherical
                    && !mono3d && flatHeldSlot != null && flatHeldSlot.yTex != 0 && flatHeldSlot.uvTex != 0 ? flatHeldSlot : null;
                final long framePts = vfiDriving && activeVfiDisplayMediaMs >= 0L
                    ? activeVfiDisplayMediaMs
                    : (displayed != null ? displayed.mediaMs : input.frameMs);
                final long frameSeq = (vfiDriving && unityOnly) ? (++vfiPresentSeq) : (displayed != null ? displayed.seq : input.frameSeq);
                final int publishedLightFormat = lighting != null ? lighting.formatCode : SURFACE_FMT_RGBA8;
                Runnable onPublished = unityOnly
                    ? () -> {
                        if (panoramaVersion != picoPanoramaVersion || !input.live) return;
                        if (panoramaVersion == 0 && picoMode && scene == picoSceneVideo)
                            gl.removeCallbacks(retryScene);
                        final boolean commit = picoMode ? acknowledgePicoSwitch(input) : switched;
                        lastPresentNs = System.nanoTime();
                        if (panoramaVersion != 0) {
                            if (publishedLightFormat == lightSurfaceFormat) {
                                gl.removeCallbacks(retryPanorama);
                                if (lightSurfaceFormat == SURFACE_FMT_RGBA8) {
                                    fp16FallbackPublishedGeneration = fp16FallbackRetryGeneration;
                                    cancelFp16FallbackRetry();
                                }
                            }
                            events.presented(input, true, framePts, commit);
                        } else events.presentedUnityRgb(input, framePts, commit);
                    }
                    : null;
                int unityDv5Mode = (picoMode && unityOnly && panoramaVersion != 0 && input.dvProfile5)
                    ? input.dv5InputMode : -1;
                if (lighting != null && light != EGL_NO_SURFACE &&
                    lighting.begin(input, frameSeq, framePts, outputGeneration,
                        unityRgbHighRes || (picoMeshOutput && !spherical && input.layout == 0), unityOnly,
                        picoMode && unityOnly, panoramaVersion, picoFlatSwapNs,
                        scene ? (sceneStereo ? 1 : input.layout) : -1, unityDv5Mode, onPublished)) {
                    lightingBegun = true;
                    int outMode = sceneZipDepth ? 0 : spherical ? 3 : (unityRgbHighRes && !picoMeshOutput && !scene ? 4 : 2);
                    draw(input, light, lighting.width, lighting.height, outMode, false, displayed, false, unityOnly);
                    if (lastDrawAborted) {
                        lighting.cancelDraw();
                        lightingBegun = false;
                        if (!drawCompositor) return false;
                    } else {
                        // Sample the display AHB before swap, never the secondary ambient-light export.
                        if (frameListener != null && picoMode && unityOnly)
                            frameListener.onFrame(input, lighting.width, lighting.height, switched, true);
                        if (scene) lighting.beforeSceneSwap(System.nanoTime());
                        long swapStartNs = System.nanoTime();
                        check(eglSwapBuffers(display, light), "lighting swap");
                        if (unityOnly) renderedEnhancement = drawSr | ((vfiDriving && !rvmDriving) ? DRAW_VFI : 0);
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
                                lighting.height, spherical, lastLightingExportNs, lastLightingExportNs - swapStartNs, input.frameSeq);
                        unitySwapped = true;
                    }
                }
            } catch (RuntimeException | OutOfMemoryError e) {
                if (lightingBegun && !swapped && lighting != null) lighting.cancelDraw();
                if (drawCompositor) {
                    // Primary compositor swap already succeeded and reported events.presented(); never roll back or falsify main commit on auxiliary lighting failure.
                    Log.w("VideoOutput", "Auxiliary lighting export failed after compositor swap", e);
                    return true;
                }
                if (e instanceof RuntimeException) {
                    if (lightSurfaceFormat == SURFACE_FMT_RGBA16F && !fp16PanoAhbFailed) {
                        fp16PanoAhbFailed = true;
                        Log.w("PicoHdr", "FP16 panorama AHB swap failed, latching RGBA8 fallback", e);
                        return present(input, switched, updateLighting, expectedRequestedLayer);
                    }
                    if (picoMode && lighting != null && reducePicoRgb(input, lighting.width, lighting.height, e.toString()))
                        return present(input, switched, updateLighting, expectedRequestedLayer);
                }
                throw e;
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
        return draw(input, target, w, h, output, switched, heldSlot, sharedMono, false);
    }
    private boolean draw(Input input,EGLSurface target,int w,int h,int output,boolean switched,HeldFrames.Slot heldSlot,boolean sharedMono,boolean unityOnly) {
        lastDrawAborted = false;
        if (input == null || input.dv5RestoreBlocked) {
            lastDrawAborted = true;
            return false;
        }
        // Scene depth also uses output 0, but renders into the Unity buffer (light).
        // Only the flat compositor window needs the headset's Y correction.
        boolean flipFlat = picoMode && picoFlatFlipY && output == 0 && target == flat;
        if (output == 0 && pulsePhase != 0) {
            sampleSyncPulseValues(System.nanoTime());
        }
        boolean rvmActiveNow = rvmPipeline != null && rvmPipeline.isVisualMixActive();
        boolean useMono3d = (output == 0 || output == 2) && chromaMode == 0 && !rvmActiveNow && isMono2StereoRendering(input);
        boolean allowVfiOut = chromaMode != 3 && !rvmActiveNow && (output == 0 || (picoMode && output == 2 && (picoSceneVideo || picoMeshOutput)));
        boolean vfiSynth = allowVfiOut && (isVfiRingRoutingActive() || (useMono3d && isMono3dVfiActive()))
            && input == active && activeVfiSynthesizedTex != 0;
        VfiFrameRing.Slot vfiKeyframe = (isRvmRingRoutingActive() && input == active && !useMono3d
                && activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY)
            ? activeVfiKeyframeSlot
            : ((chromaMode != 3 && isVfiRingRoutingActive() && input == active && !useMono3d && !vfiSynth
                    && activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY)
                ? activeVfiKeyframeSlot
                : (chromaMode != 3 && isVfiRingRoutingActive() && input == active && !useMono3d
                    && activeVfiKeyframeSlot != null && activeVfiKeyframeSlot.state == VfiFrameRing.SLOT_READY && !allowVfiOut ? activeVfiKeyframeSlot : null));
        if (vfiSwappedOwner == input && vfiSwappedSurface != null && !useMono3d && !vfiSynth && vfiKeyframe == null) {
            lastDrawAborted = true;
            return false;
        }
        boolean useHeld = !useMono3d && !vfiSynth && vfiKeyframe == null && (output == 0 || (picoMode && output == 2)) && syncActive &&
            heldSlot != null && heldSlot.yTex != 0 && heldSlot.uvTex != 0;
        drawSr = vfiSynth && enhancePipeline != null && enhancePipeline.hasFusedSharpness(activeVfiSynthesizedTex)
            ? DRAW_RCAS : 0;
        // Never filter the key mask, RVM matte, depth input or an auxiliary lighting export.
        float sharpen = chromaMode == 0 && !rvmActiveNow && (output < 2 || unityOnly) && (output != 0 || blur <= 0.0001f)
            ? pictureSharpen : 0f;
        boolean fused = drawSr == DRAW_RCAS;
        if (output == 0 && chromaMode == 0 && !useMono3d && (useHeld || vfiSynth) && input.layout == 0 && projection == 0 && depthPipeline != null && depthPipeline.isRenderingActive()) {
            current(target);
            boolean sceneDepth = picoMode && target == light;
            if (picoMode) glBindFramebuffer(GL_FRAMEBUFFER, 0);
            float aspect = screenAspect > 0 ? screenAspect : input.aspect();
            depthPipeline.drawForwardMeshStereo(
                w, h, hasDepthBuffer, sceneDepth || flipFlat,
                useHeld ? heldSlot.yTex : 0, useHeld ? heldSlot.uvTex : 0,
                vfiSynth ? activeVfiSynthesizedTex : 0,
                1f / Math.max(1, input.width), 1f / Math.max(1, input.height),
                aspect, sceneDepth ? 0f : corner, sceneDepth ? 0f : feather, crop,
                immersive, slider, relightBlend, outwardPad, roomTransmission, blur, syncPulse, syncWave,
                sceneDepth ? 1.0f : pictureSaturation, sharpen
            );
            if (sharpen > 0f) drawSr |= DRAW_SHARPEN;
            return false;
        }
        boolean useMonoHalf = (picoMode ? (output == 0 && sharedMono && (w & 1) == 0) : canUseFlatMonoHalf(output, input, useHeld)) && w >= 4;
        int drawW = useMonoHalf ? (w / 2) : w;
        boolean flatUsesVfiSample = (target == flat) && (vfiSynth || vfiKeyframe != null);
        int flatSampledTransfer = vfiSynth
            ? activeVfiSynthesizedTransfer
            : (vfiKeyframe != null ? vfiKeyframe.hdrTransfer : input.hdrTransfer);
        boolean flatSampledDv5 = flatUsesVfiSample ? false : input.dvProfile5;
        boolean flatShaderP3Out = (target == flat)
            && flatHdrOutputTransfer == HDR_OUT_DISPLAY_P3
            && surfaceMatchesHdrTransfer(flatHdrOutputTransfer, flatSampledTransfer, flatSampledDv5);
        boolean panoShaderP3Out = (target == pano)
            && panoHdrOutputTransfer == HDR_OUT_DISPLAY_P3
            && surfaceMatchesHdrOutput(panoHdrOutputTransfer, input);
        boolean shaderP3HdrOut = flatShaderP3Out || panoShaderP3Out;
        boolean directHdrOut = (target == flat && flatHdrOutputTransfer > 0 && !flatShaderP3Out
                && surfaceMatchesHdrTransfer(flatHdrOutputTransfer, flatSampledTransfer, flatSampledDv5))
            || (target == pano && panoHdrOutputTransfer > 0 && !panoShaderP3Out && surfaceMatchesHdrOutput(panoHdrOutputTransfer, input))
            || (target == light && lightHdrOutputTransfer > 0 && surfaceMatchesHdrOutput(lightHdrOutputTransfer, input));
        boolean deferDv5ToUnityPano = input.dvProfile5 && picoMode && unityOnly && output == 3 && picoPanoramaVersion != 0;
        boolean useDv5Source = input.dvProfile5 && !deferDv5ToUnityPano;
        int activeSrMode = 0;
        float activeSrStrength = 0f;
        boolean preservePrepassHdr = directHdrOut || shaderP3HdrOut;
        if (output == 0 && vfiSynth && projection == 0 && blur <= 0.0001f && !useDv5Source) {
            boolean highPixelTarget = (long) drawW * h > (picoMode ? 2_500_000L : 6_000_000L);
            if (highPixelTarget) {
                activeSrMode = NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB;
            } else if (!fused && !useMono3d && enhancePipeline != null && enhancePipeline.srMode() > 0) {
                activeSrMode = NativeVideoEnhancePipeline.SR_MODE_SGSR;
                activeSrStrength = enhancePipeline.srStrength();
            }
        } else if (output == 0 && chromaMode == 0 && !useMono3d && !useDv5Source && enhancePipeline != null && enhancePipeline.srMode() > 0 && projection == 0 && blur <= 0.0001f) {
            activeSrMode = enhancePipeline.srMode();
            activeSrStrength = enhancePipeline.srStrength();
            // On high-pixel-count targets (PICO Space Pro 7680x2160 = 16.6M px as well as converged
            // PICO 3840x1080 = 4.15M px full-width layers, or Quest >6M SBS), running 12-tap OES SGSR
            // directly per fragment costs 50M-199M OES YUV->RGB fetches/frame. Run SR once at capped
            // source/1080p resolution into an RGBA8/RGB10_A2 FBO, then sample 1 tap per pixel via fastFlatProgram.
            boolean highPixelTarget = (long) drawW * h > (picoMode ? 2_500_000L : 6_000_000L);
            if (useHeld) {
                if (highPixelTarget) {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_OFF;
                } else if (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN) {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_SGSR;
                }
            } else if (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN) {
                // Genuine Anime4K v4.0.1 Mode B outputs an upscaled SDR RGBA8 texture once per video frame;
                // FlatVideo.frag samples it via SR_MODE_PREPASS_RGB (1 tap, fastFlatProgram, zero SGSR bloat).
                current(idle);
                if (!preservePrepassHdr && vfiKeyframe == null && input.layout == 0 && enhancePipeline.prepareAnime4kRgb(input, outputGeneration)) {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB;
                } else if (highPixelTarget) {
                    activeSrMode = enhancePipeline.preparePrepassRgb(input, vfiKeyframe, outputGeneration, activeSrStrength, preservePrepassHdr)
                        ? NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB
                        : NativeVideoEnhancePipeline.SR_MODE_OFF;
                } else {
                    activeSrMode = NativeVideoEnhancePipeline.SR_MODE_SGSR;
                }
            } else if (highPixelTarget) {
                current(idle);
                activeSrMode = enhancePipeline.preparePrepassRgb(input, vfiKeyframe, outputGeneration, activeSrStrength, preservePrepassHdr)
                    ? NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB
                    : NativeVideoEnhancePipeline.SR_MODE_OFF;
            }
        }
        boolean prepassPreservedHdr = (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB)
            && preservePrepassHdr && enhancePipeline != null && !enhancePipeline.prepassIsAnime();
        int srcXfer = useMono3d ? mono2Stereo.resolveHdrTransfer(input.hdrTransfer)
            : (vfiKeyframe != null ? vfiKeyframe.hdrTransfer : input.hdrTransfer);
        float t = transitionNs > 0 ? Math.min(1f, (float) (System.nanoTime() - transitionStart) / transitionNs) : 1f;
        float flatten = foldingStart != 0 && input == active ? Math.min(1f, (float) (System.nanoTime() - foldingStart) / Math.max(1L, requestedTransitionNs)) : unfolding ? 1f - t : 0f;
        if (t >= 1f) { transitionNs = 0; unfolding = false; }
        float effectiveFlatten = picoPanoramaVersion != 0 ? 0f : Math.max(nativeEyeFlatten, output == 0 ? flatten : 0f);
        boolean waveActive = output == 0 && input.layout > 0 && effectiveFlatten > 0.0005f && effectiveFlatten < 1.0f;
        boolean useChroma = chromaMode != 0 && (output < 2
            || (unityOnly && output == 2)
            || (picoMode && unityOnly && output == 3 && picoPanoramaVersion != 0 && chromaMode == 3));
        boolean useRvm = !useChroma && !useDv5Source && rvmActiveNow && input == active && input != pendingPicoSwitch && (output < 2
            || (unityOnly && output == 2)
            || (picoMode && unityOnly && output == 3 && picoPanoramaVersion != 0));
        boolean useDv5 = useDv5Source && !vfiSynth && !useHeld && activeSrMode != NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB;
        boolean useInlineSgsr = !useChroma && !useDv5 && !useRvm && output == 0 && blur <= 0.0001f && !waveActive &&
            (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_SGSR || activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN);
        if ((useChroma || useDv5 || useRvm) && (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_SGSR
                || activeSrMode == NativeVideoEnhancePipeline.SR_MODE_ANIME_CNN)) {
            activeSrMode = NativeVideoEnhancePipeline.SR_MODE_OFF;
        }
        boolean useFastFlat = !useChroma && !useDv5 && !useRvm && fastFlatProgram != null && output == 0 && projection == 0 && !useHeld &&
            blur <= 0.0001f && !waveActive && syncPulse <= 0.001f && !useInlineSgsr;
        FlatProgram prog;
        if (useDv5) {
            if (useChroma) {
                prog = ensureDv5ChromaProgram();
                if (prog == null) {
                    useChroma = false;
                    prog = ensureDv5Program();
                }
            } else {
                prog = ensureDv5Program();
            }
            if (prog == null) {
                // Never swap un-restored ICtCp pixels into an HDR or SDR surface after DV5 shader failure.
                // On a visible display pass (output < 2 or unityOnly), block further draws on this input until stopped
                // or output switches away from DV5. On secondary ambient lighting (output >= 2 && !unityOnly), abort only lighting.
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
        } else if (useChroma) {
            FlatProgram chroma = ensureChromaProgram();
            if (chroma != null) {
                prog = chroma;
            } else {
                useChroma = false;
                prog = useFastFlat ? fastFlatProgram : (useInlineSgsr ? ensureSgsrProgram() : mainProgram);
            }
        } else if (useRvm) {
            FlatProgram rvm = ensureRvmProgram();
            if (rvm != null) {
                prog = rvm;
            } else {
                useRvm = false;
                prog = useFastFlat ? fastFlatProgram : (useInlineSgsr ? ensureSgsrProgram() : mainProgram);
            }
        } else if ((directHdrOut || shaderP3HdrOut || deferDv5ToUnityPano
                || (picoColorLutTex != 0 && (srcXfer == 1 || srcXfer == 2 || (vfiSynth && activeVfiSynthesizedTransfer > 0))))
                && !useInlineSgsr && isPicoSpaceProHardware()) {
            FlatProgram hdrProg = ensureHdrHighpProgram(useFastFlat);
            prog = hdrProg != null ? hdrProg : (useFastFlat ? fastFlatProgram : mainProgram);
        } else {
            prog = useFastFlat ? fastFlatProgram : (useInlineSgsr ? ensureSgsrProgram() : mainProgram);
        }
        int[] u = prog.uniform;

        current(target);
        if (picoMode) glBindFramebuffer(GL_FRAMEBUFFER, 0);
        glViewport(0, 0, drawW, h);
        glUseProgram(prog.id);
        // The same program also draws lighting and virtual scenes in this frame.
        glUniform1f(prog.targetY, flipFlat ? -1f : 1f);
        int sampleTexture = useMono3d ? mono2Stereo.sbsTextureId()
            : ((vfiKeyframe != null && vfiKeyframe.oesTex != 0) ? vfiKeyframe.oesTex : input.texture);
        float[] sampleMatrix = useMono3d ? mono2Stereo.sbsMatrix()
            : (vfiKeyframe != null ? vfiKeyframe.matrix : input.matrix);
        float effectiveLayout = useMono3d ? 1f : input.layout;
        int sampleW = useMono3d ? mono2Stereo.sbsWidth() : input.width;
        int sampleH = useMono3d ? mono2Stereo.sbsHeight() : input.height;
        float picoColorMode = 0f;
        if (picoColorLutTex != 0 && (output != 2 || unityOnly)) {
            float sdrMode = picoSdrColorCalibration ? 1f : 0f;
            if (useDv5) {
                picoColorMode = directHdrOut ? 0f : sdrMode;
            } else if (deferDv5ToUnityPano || directHdrOut) {
                picoColorMode = 0f;
            } else if (vfiSynth) {
                if (activeVfiSynthesizedTransfer == 1) {
                    picoColorMode = 2f;
                } else if (activeVfiSynthesizedTransfer == 2) {
                    picoColorMode = 3f;
                } else {
                    picoColorMode = sdrMode;
                }
            } else if (useHeld || (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB && !prepassPreservedHdr)) {
                picoColorMode = sdrMode;
            } else if (srcXfer == 1) {
                picoColorMode = 2f;
            } else if (srcXfer == 2) {
                picoColorMode = 3f;
            } else {
                picoColorMode = sdrMode;
            }
        }
        int effectiveHdr;
        if (useHeld || useDv5 || deferDv5ToUnityPano || directHdrOut || picoColorMode >= 1.5f) {
            effectiveHdr = 0;
        } else if (vfiSynth) {
            effectiveHdr = activeVfiSynthesizedTransfer > 0 ? activeVfiSynthesizedTransfer : 0;
        } else if (activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB) {
            effectiveHdr = prepassPreservedHdr ? srcXfer : 0;
        } else {
            effectiveHdr = srcXfer;
        }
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
        if (u[26] >= 0) glUniform1f(u[26], vfiSynth ? 2f : (useHeld ? 1f : 0f));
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
        if (prog.dv5OutputHdr >= 0) glUniform1f(prog.dv5OutputHdr, directHdrOut ? 1f : 0f);
        if (prog.dv5InputMode >= 0) glUniform1f(prog.dv5InputMode, (float) input.dv5InputMode);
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
        // Keep the slider live on a paused SR/VFI frame without rebuilding its cached texture.
        if (prog.sharpen >= 0) glUniform1f(prog.sharpen, sharpen);
        if (prog.srLuma >= 0) {
            glActiveTexture(GL_TEXTURE5);
            int srTex = vfiSynth
                ? activeVfiSynthesizedTex
                : ((activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB && enhancePipeline != null)
                    ? enhancePipeline.prepassRgbTexture()
                    : fallbackTex);
            glBindTexture(GL_TEXTURE_2D, srTex);
            glUniform1i(prog.srLuma, 5);
        }
        // Apply saturation only to direct compositor layers (0=flat, 1=pano); Unity RGB/lighting
        // outputs (output >= 2) stay neutral so Unity shaders apply _VideoSaturation once without doubling.
        if (prog.saturation >= 0) glUniform1f(prog.saturation, output < 2 ? pictureSaturation : 1.0f);
        if (prog.panoVerticalOffset >= 0) glUniform1f(prog.panoVerticalOffset, panoVerticalOffset);
        if (prog.chromaMode >= 0) glUniform1f(prog.chromaMode, useChroma ? chromaMode : 0f);
        if (prog.chromaParams >= 0) glUniform4f(prog.chromaParams, chromaTolerance, chromaSmoothness, chromaSpillSuppression, 0f);
        if (prog.rvmMask >= 0 && rvmPipeline != null) {
            long displayPtsUs = (vfiKeyframe != null && vfiKeyframe.ptsUs >= 0L)
                ? vfiKeyframe.ptsUs
                : (input.frameMs >= 0L ? input.frameMs * 1000L : -1L);
            glActiveTexture(GL_TEXTURE6);
            glBindTexture(GL_TEXTURE_2D, rvmPipeline.selectMaskTexture(displayPtsUs, outputGeneration, syncPlaying));
            glUniform1i(prog.rvmMask, 6);
        }
        if (prog.rvmMaskTexel >= 0 && rvmPipeline != null) {
            glUniform2f(prog.rvmMaskTexel, rvmPipeline.maskTexelX(), rvmPipeline.maskTexelY());
        }
        if (prog.rvmParams >= 0 && rvmPipeline != null) {
            glUniform4f(prog.rvmParams,
                rvmPipeline.threshold(),
                rvmPipeline.edgeSoftness(),
                rvmPipeline.foregroundBoost(),
                useRvm ? rvmPipeline.currentMixWeight() : 0f);
        }
        boolean applyGlslEyeSwap = stereoEyeSwap && !(picoPanoramaVersion != 0 && output >= 2);
        if (prog.eyeSwap >= 0) glUniform1f(prog.eyeSwap, applyGlslEyeSwap ? 1f : 0f);
        if (prog.colorLut >= 0 && picoColorLutTex != 0) {
            glActiveTexture(GL_TEXTURE7);
            glBindTexture(GL_TEXTURE_2D, picoColorLutTex);
            glUniform1i(prog.colorLut, 7);
        }
        if (prog.picoColorMode >= 0) glUniform1f(prog.picoColorMode, picoColorMode);
        glActiveTexture(GL_TEXTURE0);
        glDrawArrays(GL_TRIANGLE_STRIP,0,4);
        if (useInlineSgsr && prog == sgsrProgram && prog.srMode >= 0) drawSr |= DRAW_SGSR;
        if (!vfiSynth && prog.srMode >= 0 && prog.srLuma >= 0 &&
                activeSrMode == NativeVideoEnhancePipeline.SR_MODE_PREPASS_RGB)
            drawSr = enhancePipeline.prepassIsAnime() ? DRAW_ANIME : DRAW_RCAS;
        if (sharpen > 0f && !waveActive && prog.sharpen >= 0) drawSr |= DRAW_SHARPEN;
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
            Input restorePrev = (pendingPicoSwitch == input && active == input
                && pendingPicoSwitchPrevious != null && pendingPicoSwitchPrevious.live)
                ? pendingPicoSwitchPrevious : null;
            int restoreGen = (restorePrev != null) ? pendingPicoSwitchPrevGen : -1;
            if (pendingPicoSwitch == input) { pendingPicoSwitch = null; pendingPicoSwitchPrevious = null; pendingPicoSwitchPrevGen = -1; }
            if (pendingPicoSwitchPrevious == input) { pendingPicoSwitchPrevious = null; pendingPicoSwitchPrevGen = -1; }
            if (vfiBreakerOwner == input) {
                vfiBreakerOwner = null;
                vfiBreakerW = 0;
                vfiBreakerH = 0;
            }
            if (vfiSwappedOwner == input) {
                vfiSwappedOwner = null;
                vfiSwappedSurface = null;
                cancelVfiCallbacks();
                if (vfiRing != null) vfiRing.releaseReaderAndSlots(false, true);
                activeVfiKeyframeSlot = null;
                activeVfiSynthesizedTex = 0;
                activeVfiSynthesizedTransfer = -1;
                activeVfiDisplayMediaMs = -1L;
                resetRvmPresentTracking();
                resetVfiAudioDelayIfNeeded();
            }
            if (active==input) {
                active=null;
                gl.removeCallbacks(retryScene);
                if (geometryDrawScheduled) { gl.removeCallbacks(geometryRedraw); geometryDrawScheduled = false; }
                cancelIdle3DRelease();
                disableMono2Stereo(false, false);
                if (syncActive || pulsePhase != 0 || (held != null && held.count > 0)) exitSyncImmediate(true);
                if (depthPipeline != null) depthPipeline.releaseIdleResources();
                if (restorePrev == null && rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                    rvmPipeline.disable(true, "input_closed");
                    rvmOwner = null;
                }
            }
            if (input.decoder!=null) {
                current(idle);
                input.decoder.setOnFrameAvailableListener(null);
                input.surface.release(); input.decoder.release(); input.decoder=null;
                glDeleteTextures(1,new int[]{input.texture},0);
            }
            if (restorePrev != null && restorePrev.live && active == null) {
                // Candidate failed/closed before its first AHB publish ack; restore still-live previous active track cleanly.
                rollbackPendingPicoSwitch(restorePrev, restoreGen);
            }
        });
    }
    void dispose() {
        gl.post(() -> {
            pendingPicoSwitch = null;
            pendingPicoSwitchPrevious = null;
            pendingPicoSwitchPrevGen = -1;
            gl.removeCallbacks(retryPanorama);
            cancelFp16FallbackRetry();
            picoPanoramaVersion = 0;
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
                if (mono2Stereo != null) { mono2Stereo.dispose(); mono2Stereo = null; }
                if (enhancePipeline != null) { enhancePipeline.dispose(); enhancePipeline = null; }
                if (picoColorLutTex != 0) { glDeleteTextures(1, new int[] { picoColorLutTex }, 0); picoColorLutTex = 0; }
                if (rvmPipeline != null) { rvmPipeline.releaseGlAndNative(); rvmPipeline = null; }
                if (depthPipeline!=null) { depthPipeline.dispose(); depthPipeline=null; }
                releaseWindow(0); releaseWindow(1); dropWindow(light);
                if (lighting!=null) lighting.close();
                if (rvmProgram != null) { glDeleteProgram(rvmProgram.id); rvmProgram = null; }
                rvmProgramFailed = false;
                if (chromaProgram != null) { glDeleteProgram(chromaProgram.id); chromaProgram = null; }
                chromaProgramFailed = false;
                if (dv5Program != null) { glDeleteProgram(dv5Program.id); dv5Program = null; }
                dv5ProgramFailed = false;
                if (dv5ChromaProgram != null) { glDeleteProgram(dv5ChromaProgram.id); dv5ChromaProgram = null; }
                dv5ChromaProgramFailed = false;
                if (hdrFastFlatProgram != null) { glDeleteProgram(hdrFastFlatProgram.id); hdrFastFlatProgram = null; }
                if (hdrMainProgram != null) { glDeleteProgram(hdrMainProgram.id); hdrMainProgram = null; }
                hdrHighpProgramFailed = false;
                fp16PanoAhbFailed = false;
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
        // (e.g. RoutePicoPanorama calling setOnDevice3D(false, true) while RVM is active).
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
            applyGlobalAudioSyncDelayMs(syncDelayMs + (!picoMode && choreographer != null ? (int) VSYNC_GPU_PHASE_OFFSET_MS : 0));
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
            && active != null && active.live && !active.dvProfile5 && active.frameMs >= 0 && active.layout == 0 && !panoMode && flatEnabled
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

    private boolean isVfiRingRoutingActive() {
        return vfiRing != null && vfiSwappedOwner != null && vfiSwappedOwner == active
            && vfiSwappedSurface != null && vfiRing.effectiveMode() > 0;
    }

    private boolean isRvmRingRoutingActive() {
        return vfiRing != null && vfiSwappedOwner != null && vfiSwappedOwner == active
            && vfiSwappedSurface != null && vfiRing.isMattingHoldActive()
            && vfiRing.effectiveMode() == VfiFrameRing.MODE_OFF;
    }

    private boolean isMono3dVfiActive() {
        return isEs3 && chromaMode == 0 && (rvmPipeline == null || !rvmPipeline.isActiveOrExiting())
            && vfiRing != null && enhancePipeline != null
            && enhancePipeline.vfiMode() > 0 && vfiRing.effectiveMode() > 0
            && active != null && active.live && !active.dvProfile5 && !panoMode && projection == 0
            && isMono2StereoRendering(active);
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
        if ((!isVfiRingRoutingActive() && !isRvmRingRoutingActive() && !isMono3dVfiActive()) || !syncPlaying) return;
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
        if (appliedVfiAudioDelayMs != 0 || (!syncActive && !isMono2StereoBusy() && lastGlobalAudioSyncDelayMs != 0)) {
            appliedVfiAudioDelayMs = 0;
            if (!syncActive && !isMono2StereoBusy()) {
                applyGlobalAudioSyncDelayMs(0);
            }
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
            if (syncPlaying && !isVfiRingRoutingActive() && !isRvmRingRoutingActive() && !isMono2StereoBusy()) {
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
        if (vfiRing != null) {
            vfiRing.setMattingHold(false, 0L);
            // Even when prevOwner.live just flipped false on Android main thread, PlayerAPI.release(slot)
            // may still be synchronously inside ExoPlayer.release() -> MediaCodec.flush() on main.
            // Always serialize ImageReader teardown through main Looper while an owner was bound so
            // BufferQueue is never abandoned mid-flush.
            vfiRing.releaseReaderAndSlots(false, swappedBackToOwner || hadSwappedOwner);
        }
        resetVfiAudioDelayIfNeeded();
    }

    void onSurfaceSwapFailed(Input input, Surface attemptedSurface, boolean mono2StereoSwap) {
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
            if (mono2StereoSwap && mono2Stereo != null) {
                disableMono2Stereo(true, false);
            }
        });
    }

    private void syncVfiSurfaceRoute() {
        if (vfiRing == null || enhancePipeline == null) return;
        // While an async AHB track switch is still awaiting first publish confirmation, keep the
        // previous active track's live RVM ring & held frame undisturbed so timeout/close rollback
        // restores paused RVM output without losing the held slot or mask generation.
        if (pendingPicoSwitch != null && pendingPicoSwitch == active
                && rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
            return;
        }
        vfiSuppressedByNativeAlpha = (chromaMode == 3);
        if (isMono2StereoBusy()) {
            teardownVfiSurfaceRoute(true);
            if (chromaMode != 3 && isMono3dVfiActive()) {
                if (active != null) {
                    vfiBreakerOwner = active;
                    vfiBreakerW = active.width;
                    vfiBreakerH = active.height;
                }
                scheduleVfiVsync();
            }
            return;
        }
        boolean wantRvmRing = isEs3
            && picoMode && !bridge.IsPicoEmulator()
            && chromaMode == 0
            && rvmPipeline != null && rvmPipeline.isActiveOrExiting()
            && !isMono2StereoBusy()
            && (depthPipeline == null || !depthPipeline.isActiveOrExiting())
            && active != null && active.live && !active.dvProfile5
            && (projection == 0 || (projection == 1 && rvmPipeline.isVr180Enabled()))
            && (flatEnabled || picoSceneVideo || picoMeshOutput || picoPanoramaVersion != 0 || panoMode)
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
            && (!picoMode || !bridge.IsPicoEmulator())
            && enhancePipeline.vfiMode() > 0
            && vfiRing.effectiveMode() > 0
            && (depthPipeline == null || !depthPipeline.isActiveOrExiting())
            && active != null && active.live && !active.dvProfile5
            && !panoMode && picoPanoramaVersion == 0 && (flatEnabled || picoSceneVideo || picoMeshOutput) && projection == 0
            && active.width >= 64 && active.height >= 64
            && active.width <= 4096 && active.height <= 4096;

        if (wantVfi) {
            if (syncActive) {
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
        if (rvmRouting && pendingPicoSwitch != null && pendingPicoSwitch == active) return;
        current(idle);
        VfiFrameRing.Slot latest = vfiRing.latestReadySlot();
        if (latest != null) {
            lastDecoderFrameNs = System.nanoTime();
            notifyColorInfoIfChanged(active);
            if (active.dvProfile5) {
                if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                    rvmPipeline.disable(true, "dv5_unsupported");
                    rvmOwner = null;
                }
                syncVfiSurfaceRoute();
                return;
            }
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
        if (latest != null) {
            if (lastVfiSlotHdrTransfer >= 0 && latest.hdrTransfer != lastVfiSlotHdrTransfer) {
                activeVfiSynthesizedTex = 0;
                if (enhancePipeline != null) enhancePipeline.resetAllState();
            }
            lastVfiSlotHdrTransfer = latest.hdrTransfer;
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
        boolean preserveHdrVfi = latest != null && vfiShouldPreserveHdr(active, latest.hdrTransfer);
        if (!syncPlaying && latest != null) {
            if (depthActive && enhancePipeline != null
                    && enhancePipeline.bakeVfiKeyframeRgb(latest, active.width, active.height, active.layout, preserveHdrVfi)) {
                activeVfiSynthesizedTex = enhancePipeline.vfiRgbTexture();
                activeVfiSynthesizedTransfer = preserveHdrVfi ? latest.hdrTransfer : 0;
            } else {
                activeVfiSynthesizedTex = 0;
                activeVfiSynthesizedTransfer = -1;
            }
            activeVfiKeyframeSlot = latest;
            activeVfiDisplayMediaMs = latest.mediaMs;
            if (depthActive) vfiRing.markSlotSampledByGpu(latest);
            drawActive(true);
        } else {
            if (latest != null && enhancePipeline != null) {
                long nextVsyncNs = Math.max(lastVfiVsyncNs + vsyncPeriodNs, lastDecoderFrameNs);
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

        if (isMono3dVfiActive() && mono3dVfiClockReady && enhancePipeline != null) {
            current(idle);
            long workStartNs = System.nanoTime();
            long predictedDisplayNs = refNs + 2L * Math.max(6_000_000L, vsyncPeriodNs);
            long leadNs = 52_000_000L;
            long targetPtsUs = Math.round(((predictedDisplayNs - leadNs) - mono3dVfiClockOffsetNs) / 1000.0);
            float fusedRcas = (chromaMode == 0 && enhancePipeline.srMode() > 0) ? enhancePipeline.srStrength() : 0f;
            boolean preserveHdrMono = vfiShouldPreserveHdr(active, lastMono3dVfiHdrTransfer);
            int outTex = enhancePipeline.synthesizeExternalStereoAt(targetPtsUs, outputGeneration, false, fusedRcas, preserveHdrMono);
            activeVfiSynthesizedTex = outTex;
            activeVfiSynthesizedTransfer = outTex != 0 ? (preserveHdrMono ? lastMono3dVfiHdrTransfer : 0) : -1;
            activeVfiKeyframeSlot = null;
            activeVfiDisplayMediaMs = targetPtsUs / 1000L;
            long vfiWorkNs = System.nanoTime() - workStartNs;
            boolean needLight = (lastVfiLightSeq != active.frameSeq);
            if (needLight) lastVfiLightSeq = active.frameSeq;
            drawActive(needLight);
            vfiHasPresentedFrame = true;
            vfiRing.recordRenderTelemetry(
                vfiWorkNs, vsyncDeltaNs, vsyncPeriodNs,
                enhancePipeline.isVfiHolding(), enhancePipeline.lastClashRatio(), "mono3d-npu"
            );
            if (vfiRing.effectiveMode() == VfiFrameRing.MODE_OFF) {
                activeVfiSynthesizedTex = 0;
                return;
            }
            scheduleVfiVsync();
            return;
        }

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
        boolean crossTransfer = sel.interpolate && sel.slotB != null && sel.slotA.hdrTransfer != sel.slotB.hdrTransfer;
        if (sel.interpolate && sel.slotB != null && !crossTransfer && enhancePipeline != null) {
            boolean picoMonoHalf = picoMode && !panoMode && picoPanoramaVersion == 0 && !picoSceneVideo && !picoMeshOutput
                && active.layout == 0 && !syncActive && !isMono2StereoRendering(active) && (flatWidth & 1) == 0;
            int effectiveFlatW = ((picoMonoHalf || canUseFlatMonoHalf(0, active, false)) && flatWidth >= 4) ? (flatWidth / 2) : flatWidth;
            boolean highPixelTarget = (long) effectiveFlatW * flatHeight > (picoMode ? 2_500_000L : 6_000_000L);
            float fusedRcas = (chromaMode == 0 && highPixelTarget && enhancePipeline.srMode() > 0) ? enhancePipeline.srStrength() : 0f;
            boolean preserveHdrVfi = vfiShouldPreserveHdr(active, sel.slotA.hdrTransfer)
                && vfiShouldPreserveHdr(active, sel.slotB.hdrTransfer);
            boolean ok = enhancePipeline.synthesizeVfiFrame(
                sel.slotA, sel.slotB,
                active.width, active.height, active.layout, outputGeneration,
                sel.phase, false, fusedRcas, vfiRing.synthesisPixelLimit(picoMode && !depthActive && active.layout == 0),
                preserveHdrVfi
            );
            vfiRing.markSlotSampledByGpu(sel.slotA);
            vfiRing.markSlotSampledByGpu(sel.slotB);
            if (ok) {
                activeVfiSynthesizedTex = enhancePipeline.vfiRgbTexture();
                activeVfiSynthesizedTransfer = preserveHdrVfi ? sel.slotA.hdrTransfer : 0;
                activeVfiKeyframeSlot = sel.slotA;
            } else {
                VfiFrameRing.Slot chosen = sel.phase < 0.5f ? sel.slotA : sel.slotB;
                if (!depthActive && canSkipRedundantSwap && prevSynthTex == 0 && prevKey == chosen) {
                    vfiRing.recordSkippedCadenceVsync(vsyncDeltaNs, vsyncPeriodNs);
                    scheduleVfiVsync();
                    return;
                }
                boolean preserveHdrChosen = vfiShouldPreserveHdr(active, chosen.hdrTransfer);
                activeVfiKeyframeSlot = chosen;
                if (depthActive && enhancePipeline.bakeVfiKeyframeRgb(chosen, active.width, active.height, active.layout, preserveHdrChosen)) {
                    activeVfiSynthesizedTex = enhancePipeline.vfiRgbTexture();
                    activeVfiSynthesizedTransfer = preserveHdrChosen ? chosen.hdrTransfer : 0;
                } else {
                    activeVfiSynthesizedTex = 0;
                    activeVfiSynthesizedTransfer = -1;
                }
            }
        } else {
            VfiFrameRing.Slot chosen;
            if (crossTransfer && sel.slotB != null) {
                if (flatHdrOutputTransfer > 0 && flatTransferMatchesSlot(flatHdrOutputTransfer, sel.slotB.hdrTransfer) && !flatTransferMatchesSlot(flatHdrOutputTransfer, sel.slotA.hdrTransfer)) {
                    chosen = sel.slotB;
                } else if (flatHdrOutputTransfer > 0 && flatTransferMatchesSlot(flatHdrOutputTransfer, sel.slotA.hdrTransfer) && !flatTransferMatchesSlot(flatHdrOutputTransfer, sel.slotB.hdrTransfer)) {
                    chosen = sel.slotA;
                } else {
                    chosen = sel.phase < 0.5f ? sel.slotA : sel.slotB;
                }
            } else {
                chosen = sel.slotA;
            }
            if (flatHdrOutputTransfer > 0 && chosen != null && !flatTransferMatchesSlot(flatHdrOutputTransfer, chosen.hdrTransfer)) {
                VfiFrameRing.Slot latest = vfiRing.latestReadySlot();
                if (latest != null && flatTransferMatchesSlot(flatHdrOutputTransfer, latest.hdrTransfer)) {
                    chosen = latest;
                }
            }
            boolean preserveHdrVfi = chosen != null && vfiShouldPreserveHdr(active, chosen.hdrTransfer);
            activeVfiKeyframeSlot = chosen;
            if (depthActive && enhancePipeline != null
                    && enhancePipeline.bakeVfiKeyframeRgb(chosen, active.width, active.height, active.layout, preserveHdrVfi)) {
                activeVfiSynthesizedTex = enhancePipeline.vfiRgbTexture();
                activeVfiSynthesizedTransfer = preserveHdrVfi ? chosen.hdrTransfer : 0;
            } else {
                activeVfiSynthesizedTex = 0;
                activeVfiSynthesizedTransfer = -1;
            }
            if (depthActive) vfiRing.markSlotSampledByGpu(chosen);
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
