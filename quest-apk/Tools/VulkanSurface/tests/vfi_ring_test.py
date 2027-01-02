"""OpenJDK unit test for VfiFrameRing zero-copy ImageReader ring, GPU fence retirement,
microsecond VSync PLL phase pacing, 60fps steady cadence limiter, and 2-stage budget breaker."""
from __future__ import annotations

import os
import subprocess
import sys
import tempfile
from pathlib import Path


def main() -> int:
    repo_root = Path(__file__).resolve().parents[4]
    jdk = repo_root.parent / ".toolchain/Unity/6000.0.85f2/Editor/Data/PlaybackEngines/AndroidPlayer/OpenJDK/bin"
    if not (jdk / "javac.exe").is_file() and os.environ.get("JAVA_HOME"):
        jdk = Path(os.environ["JAVA_HOME"]) / "bin"
    javac = jdk / "javac.exe"
    java = jdk / "java.exe"
    if not javac.exists():
        raise FileNotFoundError(f"OpenJDK javac not found: {javac}")

    src_file = Path(__file__).resolve().parents[3] / "Assets/Plugins/Android/VfiFrameRing.java"
    ring_src = src_file.read_text(encoding="utf-8")
    vo_src = src_file.with_name("VideoOutput.java").read_text(encoding="utf-8")
    # Use the production seek and timestamp matching code, alongside the synthetic clock fixtures.
    seek_src = (
        vo_src[vo_src.index("        static final class FrameMeta"):vo_src.index("        static boolean isDolbyVisionProfile5Codec")]
        + vo_src[vo_src.index("        private boolean awaitingSeekFrame"):vo_src.index("        long surfaceTextureSeq")]
        + vo_src[vo_src.index("        synchronized void metadata("):vo_src.index("        synchronized void retargetRequestedMs(")]
        + vo_src[vo_src.index("        synchronized int beginSeek("):vo_src.index("        synchronized int takeTimeAndCheckDv5(")]
        + vo_src[vo_src.index("        synchronized long[] takeTimePrecise("):vo_src.index("        float aspect()")]
    )
    teardown_slice = vo_src[vo_src.index("    private void teardownVfiSurfaceRoute("):vo_src.index("    void onSurfaceSwapFailed(")]
    assert "swappedBackToOwner || hadSwappedOwner" in teardown_slice, (
        "teardownVfiSurfaceRoute must serialize ImageReader close through main Looper even after prevOwner.live turns false"
    )
    body = ring_src[ring_src.index("final class VfiFrameRing") :]
    sr = src_file.with_name("NativeVideoEnhancePipeline.java").read_text(encoding="utf-8")
    prepass = sr[sr.index("    boolean preparePrepassRgb("):sr.index("    private void drawQuad(")]
    ensure_target = sr[sr.index("    private void ensurePrepassTarget("):sr.index("    private void releaseVfiOutTarget(")]
    luma = sr[sr.index("    private boolean prepareVfiLumaPair("):sr.index("    private void extractVfiLuma(")]

    work = Path(tempfile.mkdtemp(prefix="abp-vfi-ring-test-")).resolve()
    try:
        harness = work / "VfiRingHarness.java"
        harness.write_text(
            """
import java.io.IOException;
import java.time.Duration;
import java.util.*;

class android {
    static class graphics {
        static class ImageFormat { static final int PRIVATE = 34; }
    }
}
class ImageFormat { static final int PRIVATE = 34; }
class Rect {
    int left, top, right, bottom;
    Rect(int l, int t, int r, int b) { left = l; top = t; right = r; bottom = b; }
    int width() { return right - left; }
    int height() { return bottom - top; }
}
class HardwareBuffer {
    final int w, h;
    boolean closed;
    HardwareBuffer(int w, int h) { this.w = w; this.h = h; }
    int getWidth() { return w; }
    int getHeight() { return h; }
    void close() { if (closed) throw new AssertionError("double close HB"); closed = true; }
}
class SyncFence implements AutoCloseable {
    boolean isValid() { return true; }
    boolean await(Duration d) throws IOException { return true; }
    public void close() {}
}
class Image {
    final HardwareBuffer hb;
    final long tsNs;
    final Rect crop;
    boolean closed;
    ImageReader ownerReader;
    long activeFence;
    Image(int bw, int bh, long tsNs, Rect crop) {
        this.hb = new HardwareBuffer(bw, bh);
        this.tsNs = tsNs;
        this.crop = crop;
    }
    SyncFence getFence() { return new SyncFence(); }
    HardwareBuffer getHardwareBuffer() { return hb; }
    int getDataSpace() { return 0; }
    int getWidth() { return hb.w; }
    int getHeight() { return hb.h; }
    long getTimestamp() { return tsNs; }
    Rect getCropRect() { return crop; }
    void close() {
        if (closed) throw new AssertionError("double close Image");
        if (activeFence != 0L && VfiRingHarness.isFenceUnsignaled(activeFence)) {
            VfiRingHarness.prematureFenceCloses++;
        }
        closed = true;
        if (ownerReader != null) ownerReader.acquiredCount--;
    }
}
class Surface { boolean released; void release() { released = true; } }
class Process { static final int THREAD_PRIORITY_DISPLAY = -4; }
class Build { static class VERSION { static int SDK_INT = 33; } }
class Log {
    static void i(String t, String m) {}
    static void w(String t, String m) {}
    static void w(String t, String m, Throwable e) {}
}
class HandlerThread {
    HandlerThread(String n, int p) {}
    void start() {}
    int getLooper() { return 0; }
    boolean quitSafely() { return true; }
}
class Handler {
    static boolean deferMainPosts;
    static final ArrayDeque<Runnable> mainQueue = new ArrayDeque<>();
    static final ArrayDeque<Runnable> delayedQueue = new ArrayDeque<>();
    final int looper;
    Handler(int l) { this.looper = l; }
    boolean post(Runnable r) {
        if (looper == Looper.MAIN_LOOPER && deferMainPosts) {
            mainQueue.addLast(r);
            return true;
        }
        r.run();
        return true;
    }
    boolean postDelayed(Runnable r, long delayMs) {
        delayedQueue.addLast(r);
        return true;
    }
    static void drainMainQueue() {
        while (!mainQueue.isEmpty()) mainQueue.removeFirst().run();
    }
    static void runDelayedTasks() {
        int n = delayedQueue.size();
        for (int i = 0; i < n; i++) delayedQueue.removeFirst().run();
    }
}
class Looper {
    static final int MAIN_LOOPER = 1;
    static int getMainLooper() { return MAIN_LOOPER; }
}
class ImageReader {
    interface OnImageAvailableListener { void onImageAvailable(ImageReader r); }
    static ImageReader last;
    final int w, h, fmt, max;
    final Surface surf = new Surface();
    OnImageAvailableListener listener;
    final ArrayDeque<Image> queue = new ArrayDeque<>();
    boolean closed;
    boolean enforceMaxImages;
    int acquiredCount;
    int maxImagesHits;
    ImageReader(int w, int h, int fmt, int max) { this.w = w; this.h = h; this.fmt = fmt; this.max = max; }
    static ImageReader newInstance(int w, int h, int fmt, int max, long usage) {
        last = new ImageReader(w, h, fmt, max);
        return last;
    }
    Surface getSurface() { return surf; }
    void setOnImageAvailableListener(OnImageAvailableListener l, Handler h) { listener = l; }
    Image acquireNextImage() {
        if (queue.isEmpty()) return null;
        if (enforceMaxImages && acquiredCount >= max) {
            maxImagesHits++;
            throw new IllegalStateException("maxImages (" + max + ") has already been acquired");
        }
        Image img = queue.pollFirst();
        if (img != null) {
            img.ownerReader = this;
            acquiredCount++;
        }
        return img;
    }
    void push(Image img) { queue.addLast(img); if (listener != null) listener.onImageAvailable(this); }
    void close() { closed = true; }
}
class GLES11Ext { static final int GL_TEXTURE_EXTERNAL_OES = 0x8D65; }
class GLES20 {
    static final int GL_TEXTURE_MIN_FILTER = 1, GL_TEXTURE_MAG_FILTER = 2, GL_TEXTURE_WRAP_S = 3, GL_TEXTURE_WRAP_T = 4;
    static final int GL_LINEAR = 5, GL_CLAMP_TO_EDGE = 6;
    static void glGenTextures(int n, int[] ids, int off) { ids[off] = 1; }
    static void glBindTexture(int t, int id) {}
    static void glTexParameteri(int t, int p, int v) {}
    static void glDeleteTextures(int n, int[] ids, int off) {}
    static void glFinish() {}
}
class GLES30 {
    static final int GL_SYNC_GPU_COMMANDS_COMPLETE = 0x9117;
    static final int GL_SYNC_FLUSH_COMMANDS_BIT = 0x1;
    static final int GL_ALREADY_SIGNALED = 0x911A;
    static final int GL_CONDITION_SATISFIED = 0x911C;
    static final int GL_WAIT_FAILED = 0x911D;
    static final int GL_RGB10_A2 = 0x8059, GL_RGBA8 = 0x8058, GL_UNSIGNED_INT_2_10_10_10_REV = 0x8368;
    static long glFenceSync(int c, int f) { return 1L; }
    static int glClientWaitSync(long s, int f, long t) { return GL_ALREADY_SIGNALED; }
    static void glDeleteSync(long s) {}
}
class PlayerAPI {
    static long BindHardwareBufferToOesTexture(HardwareBuffer b, int t) { return 100L; }
    static void DestroyHardwareBufferEglImage(long h) {}
}
class VideoOutput {
    static class Decoder {
        boolean live = true;
        long frameSeq = 0;
        long frameMs = -1;
        int texture = 1, width = 1920, height = 1080, hdrTransfer = 2, layout;
        float[] matrix = new float[16];
        long frameReleaseNs;
        int sourceTransfer, codecTransfer, colorSpace, codecColorStandard;
        String sampleMimeType, codecs, currentDecoderName, frameDecoderName;
        final ArrayDeque<FrameMeta> times = new ArrayDeque<>();
        void updateTransfer(int ds) {}
"""
            + seek_src
            + """
    }
    static class Input extends Decoder {
        final Map<Long, long[]> meta = new HashMap<>();
        @Override long[] takeTimePrecise(long tsNs, int ds) {
            return meta.containsKey(tsNs) ? meta.remove(tsNs) : super.takeTimePrecise(tsNs, ds);
        }
    }
}
"""
            + body
            + """
// Exercise the production prepass, real ensurePrepassTarget failure latch, and cache with the actual slots selected below.
class Prepass {
    static final String TAG = "test";
    static final int GL_FRAMEBUFFER = 0, GL_TEXTURE0 = 0, GL_RGBA = 0x1908, GL_UNSIGNED_BYTE = 0x1401;
    boolean isEs3 = true;
    int prepassFbo, prepassTex, prepassW, prepassH, prepassProg = 1, prepassOes, prepassTransform, prepassTexel,
        prepassStrength, prepassLayout, prepassHdr = 4, prepassPos;
    int prepassHdrProg = 2, prepassHdrPos, prepassHdrOes, prepassHdrTransform, prepassHdrTexel, prepassHdrStrength, prepassHdrLayout, prepassHdrU = 4;
    int prepassBakedOes, prepassBakedGen, prepassBakedSrcW, prepassBakedSrcH, prepassBakedLayout;
    long prepassBakedSeq;
    float prepassBakedStrength, prepassBakedHdr;
    boolean prepassReady, lastPrepassWasAnime, prepassTenBit, prepassTenBitFailed, allowTenBit = true;
    int draws, texture, createTargetCalls, lastCreatedInternalFmt;
    float[] matrix;
    float hdr;
    void ensurePrepassProgram() {}
    boolean ensurePrepassHdrProgram() { return true; }
    int[] resolvePrepassSize(int w, int h) { return new int[]{w,h}; }
    void deleteFboTex(int fbo, int tex) {}
    int[] createTarget(int w, int h, int internalFmt, int fmt, int type) {
        createTargetCalls++;
        lastCreatedInternalFmt = internalFmt;
        if (internalFmt == GLES30.GL_RGB10_A2 && !allowTenBit) {
            throw new IllegalStateException("mock RGB10_A2 FBO unsupported");
        }
        return new int[]{100 + createTargetCalls, 200 + createTargetCalls};
    }
    void glBindFramebuffer(int a, int b) {}
    void glViewport(int a, int b, int c, int d) {}
    void glUseProgram(int a) {}
    void glActiveTexture(int a) {}
    void glUniform1i(int a, int b) {}
    void glUniform2f(int a, float b, float c) {}
    void glBindTexture(int target, int id) { texture = id; }
    void glUniformMatrix4fv(int a, int b, boolean c, float[] m, int d) { matrix = m; }
    void glUniform1f(int loc, float v) { if (loc == prepassHdr) hdr = v; }
    void drawQuad(int a) { draws++; }
""" + prepass + "\n" + ensure_target + """
}
class Luma {
    int vfiLumaTexA = 11, vfiLumaTexB = 12, vfiLumaFboA = 21, vfiLumaFboB = 22;
    int vfiSrcW = 1920, vfiSrcH = 1080, vfiFlowLayout, vfiFlowGen;
    VfiFrameRing.Slot vfiFlowSlotA, vfiFlowSlotB;
    long vfiFlowPairSeqA, vfiFlowPairSeqB;
    boolean vfiFlowReady;
    int draws;
    Map<Integer, Integer> contents = new HashMap<>();
    void extractVfiLuma(int fbo, int tex, int oes, float[] m, int hdr, int w, int h, int layout) {
        assert fbo == tex + 10 && w == 1920 && h == 1080;
        contents.put(tex, oes);
        draws++;
    }
    void check(VfiFrameRing.Slot a, VfiFrameRing.Slot b, int layout, int gen, int extractions) {
        int before = draws;
        assert prepareVfiLumaPair(a, b, layout, gen) == (extractions != 0);
        assert draws - before == extractions;
        assert contents.get(vfiLumaTexA) == a.oesTex && contents.get(vfiLumaTexB) == b.oesTex;
        vfiFlowReady = true;
    }
""" + luma + """
}
public class VfiRingHarness {
    static final Set<Long> unsignaledFences = new HashSet<>();
    static int prematureFenceCloses = 0;
    static boolean isFenceUnsignaled(long fence) { return unsignaledFences.contains(fence); }
    static void glGenTextures(int n, int[] ids, int off) { ids[off] = 1; }
    static void glBindTexture(int t, int id) {}
    static void glTexParameteri(int t, int p, int v) {}
    static void glDeleteTextures(int n, int[] ids, int off) {}
    static final int GL_TEXTURE_MIN_FILTER = 1, GL_TEXTURE_MAG_FILTER = 2, GL_TEXTURE_WRAP_S = 3, GL_TEXTURE_WRAP_T = 4;
    static final int GL_LINEAR = 5, GL_CLAMP_TO_EDGE = 6;

    public static void main(String[] args) {
        VideoOutput.Input seek = new VideoOutput.Input();
        int first = seek.beginSeek(40_000);
        seek.onRendererSeek(first);
        int second = seek.beginSeek(40_200);
        seek.metadata(1, 40_000_000L, 0, 0, "", "", 0, 0, "");
        seek.metadata(2, 40_001_000L, 0, 0, "", "", 0, 0, "");
        seek.onRendererSeek(second);
        seek.metadata(3, 40_200_000L, 0, 0, "", "", 0, 0, "");
        assert seek.takeTimePrecise(1, 0) == null && seek.takeTime(2) == -1;
        assert seek.isAwaitingSeekFrame(System.nanoTime()) && seek.frameSeq == 0;
        assert seek.takeTimePrecise(3, 0)[0] == 40_200_000L;
        int third = seek.beginSeek(90_000); // seek during EGLImage binding
        assert !seek.consumeCurrentFrame(40_200, System.nanoTime(), second) && seek.frameMs == -1;
        seek.onRendererSeek(third);
        seek.metadata(4, 87_000_000L, 0, 0, "", "", 0, 0, "");
        assert seek.takeTime(4) == 87_000L && seek.consumeCurrentFrame(87_000, System.nanoTime(), third);
        seek.setPlayerBuffering(true);
        assert seek.isAwaitingSeekFrame(System.nanoTime() + 2_000_000_000L);
        seek.onPlayerReady();
        assert !seek.isAwaitingSeekFrame(System.nanoTime() + 501_000_000L);

        VideoOutput.Input input = new VideoOutput.Input();
        final Set<Long> liveEglImages = new HashSet<>();
        unsignaledFences.clear();
        final long[] nextId = { 1000L };
        final int[] finishCalls = { 0 };

        VfiFrameRing.GlBridge mockGl = new VfiFrameRing.GlBridge() {
            int nextTex = 10;
            public int genOesTexture() { return ++nextTex; }
            public void deleteOesTexture(int tex) {}
            public long bindHardwareBuffer(HardwareBuffer buffer, int oesTex) {
                if (input.seekGen == 0) input.beginSeek(0L);
                long id = ++nextId[0];
                liveEglImages.add(id);
                return id;
            }
            public void destroyEglImage(long eglImage) {
                if (!liveEglImages.remove(eglImage)) throw new AssertionError("double destroy EGLImage");
            }
            public long createGpuFence() {
                long f = ++nextId[0];
                unsignaledFences.add(f);
                return f;
            }
            public boolean isGpuFenceSignaled(long fence) {
                return !unsignaledFences.contains(fence);
            }
            public void finishGpu() {
                finishCalls[0]++;
                unsignaledFences.clear();
            }
            public void deleteGpuFence(long fence) {
                // glDeleteSync only deletes the sync handle; it does NOT mean GPU commands finished.
                // Keep unsignaledFences intact until GPU completion so Image.close() catches premature releases.
            }
        };

        Handler gl = new Handler(0);
        VfiFrameRing ring = new VfiFrameRing(mockGl, gl, () -> {}, () -> { throw new AssertionError("unexpected fallback"); });
        ring.setRequestedMode(VfiFrameRing.MODE_FULL_FPS);
        if (!ring.ensureReader(input, 1920, 1080)) throw new AssertionError("ensureReader failed");

        // The first bind overlaps a seek. Nothing from that image may survive in the ring.
        input.metadata(10, 40_000_000L, 0, 0, "", "", 0, 0, "");
        Image old = new Image(1920, 1080, 10, new Rect(0, 0, 1920, 1080));
        ImageReader.last.push(old);
        assert old.closed && old.hb.closed && liveEglImages.isEmpty();
        assert ring.latestReadySlot() == null && input.frameSeq == 0;
        input.onRendererSeek(input.seekGen);
        ring.flushFrames();

        // 1. Verify crop transform matrix maps top (p.y=0 -> y_in=1) to cropTop/bufH and bottom (p.y=1 -> y_in=0) to cropBottom/bufH
        float[] m = new float[16];
        VfiFrameRing.fillCropTransformMatrix(m, 1920, 1088, 0, 0, 1920, 1080);
        float topV = m[5] * 1.0f + m[13];
        float botV = m[5] * 0.0f + m[13];
        if (Math.abs(topV - 0.0f) > 1e-5f || Math.abs(botV - (1080f / 1088f)) > 1e-5f) {
            throw new AssertionError("bad crop transform: topV=" + topV + " botV=" + botV);
        }

        // 2. Feed 24fps frames (41,667 us period) and verify GPU fence blocks premature Image close
        long baseReleaseNs = 1_000_000_000L;
        long periodUs = 41_667L;
        List<Image> delivered = new ArrayList<>();
        for (int i = 0; i < 4; i++) {
            long ptsUs = i * periodUs;
            long relNs = baseReleaseNs + ptsUs * 1000L;
            input.meta.put(relNs, new long[] { ptsUs, relNs, 0L });
            Image img = new Image(1920, 1088, relNs, new Rect(0, 0, 1920, 1080));
            delivered.add(img);
            ImageReader.last.push(img);
        }

        // Sample display VSync on 90Hz panel (11.11ms period) inside pair [1..2]
        long vsyncPeriodNs = 11_111_111L;
        // Lead is ~53.3ms; choose vsyncFrameNs so predictedDisplayNs - leadNs lands halfway between frame 1 and frame 2 (62,500 us)
        long targetMediaNs = 62_500_000L;
        long leadNs = Math.round(41_667_000.0 * 1.28);
        long vsyncNs = baseReleaseNs + targetMediaNs + leadNs - 2L * vsyncPeriodNs;
        // Frame 4 arrived early. It must not evict flow for the next displayed pair (2,3).
        assert ring.latestReadySlot().seq == 4;
        assert ring.pairForPrewarm(vsyncNs, vsyncPeriodNs, 1f, 150_000_000L) == null;
        assert ring.pairForPrewarm(vsyncNs + 100_000_000L, vsyncPeriodNs, 1f, 0L) == null;
        VfiFrameRing.Selection warm = ring.pairForPrewarm(vsyncNs, vsyncPeriodNs, 1f, 0L);
        assert warm != null && warm.slotA.seq == 2 && warm.slotB.seq == 3;
        assert !delivered.get(0).closed;
        VfiFrameRing.Selection sel = ring.selectForDisplay(vsyncNs, vsyncPeriodNs, 1.0f, 0L, true);
        if (sel == null || !sel.interpolate || sel.slotA.seq != 2 || sel.slotB.seq != 3) {
            throw new AssertionError("expected interpolation between seq 2 and 3, got interpolate=" + (sel != null && sel.interpolate));
        }
        if (Math.abs(sel.phase - 0.5f) > 0.05f) {
            throw new AssertionError("expected phase ~0.5, got " + sel.phase);
        }

        Prepass sr = new Prepass();
        assert sr.preparePrepassRgb(input, sel.slotA, 7, 1f);
        assert sr.texture == sel.slotA.oesTex && sr.matrix == sel.slotA.matrix && sr.hdr == sel.slotA.hdrTransfer;
        assert sr.prepassBakedOes == sr.texture && sr.prepassBakedSeq == sel.slotA.seq;
        assert sr.preparePrepassRgb(input, sel.slotA, 7, 1f) && sr.draws == 1;
        assert sr.preparePrepassRgb(input, sel.slotB, 7, 1f) && sr.draws == 2;
        assert sr.texture == sel.slotB.oesTex && sr.prepassBakedSeq == sel.slotB.seq;
        assert sr.preparePrepassRgb(input, null, 7, 1f) && sr.draws == 3;
        assert sr.texture == input.texture && sr.matrix == input.matrix && sr.hdr == input.hdrTransfer;
        assert sr.preparePrepassRgb(input, ring.latestReadySlot(), 7, 1f) && sr.draws == 4;
        assert sr.texture == ring.latestReadySlot().oesTex; // same sequence, different OES source
        // Verify preserveHdr=true keeps PQ unmapped (hdr=0) in 10-bit mode, invalidates cache on SDR switch,
        // and latches 10-bit FBO failure with zero per-frame reallocation thrashing.
        input.hdrTransfer = 1;
        assert sr.preparePrepassRgb(input, null, 7, 1f, true) && sr.draws == 5;
        assert sr.prepassTenBit && sr.hdr == 0f && sr.lastCreatedInternalFmt == GLES30.GL_RGB10_A2;
        assert sr.preparePrepassRgb(input, null, 7, 1f, true) && sr.draws == 5; // 10-bit cache hit
        assert sr.preparePrepassRgb(input, null, 7, 1f, false) && sr.draws == 6; // SDR mode re-bakes with hdr=1
        assert !sr.prepassTenBit && sr.hdr == 1f && sr.lastCreatedInternalFmt == GLES30.GL_RGBA8;
        sr.allowTenBit = false;
        int callsBeforeFail = sr.createTargetCalls;
        assert !sr.preparePrepassRgb(input, null, 7, 1f, true); // tries RGB10_A2 once, latches failure, does NOT allocate discarded RGBA8
        assert sr.prepassTenBitFailed && sr.createTargetCalls == callsBeforeFail + 1 && sr.draws == 6;
        for (int rep = 0; rep < 5; rep++) {
            assert !sr.preparePrepassRgb(input, null, 7, 1f, true);
        }
        assert sr.createTargetCalls == callsBeforeFail + 1; // zero per-frame reallocation loop!
        // SDR prepass still works cleanly after 10-bit prepass latch
        assert sr.preparePrepassRgb(input, null, 7, 1f, false) && sr.draws == 7;
        sr.allowTenBit = true;
        sr.prepassTenBitFailed = false;
        input.hdrTransfer = 0;

        Luma luma = new Luma();
        VfiFrameRing.Slot a = sel.slotA, b = sel.slotB, c = ring.latestReadySlot();
        luma.check(a, b, 0, 7, 2);
        luma.check(a, b, 0, 7, 0);
        luma.check(b, c, 0, 7, 1);
        luma.check(a, b, 0, 7, 2);
        luma.check(b, c, 1, 7, 2); // layout changed
        luma.check(c, a, 1, 8, 2); // seek / output generation
        luma.vfiFlowReady = false;
        luma.check(a, b, 1, 8, 2); // targets recreated
        luma.vfiFlowSlotA = luma.vfiFlowSlotB = null;
        luma.check(a, b, 1, 8, 2); // external stereo has overwritten the same FBOs
        long seq = b.seq;
        b.seq += 100;
        luma.check(b, c, 1, 8, 2); // same slot and OES name, different decoder frame
        b.seq = seq;

        Luma rolling = new Luma();
        VfiFrameRing.Slot[] q = {a, b, c};
        for (int i = 0; i < 719; i++) {
            VfiFrameRing.Slot left = q[i % 3], right = q[(i + 1) % 3];
            long oldLeft = left.seq, oldRight = right.seq;
            left.seq = i + 1; right.seq = i + 2;
            rolling.check(left, right, 0, 1, i == 0 ? 2 : 1);
            rolling.check(left, right, 0, 1, 0);
            left.seq = oldLeft; right.seq = oldRight;
        }
        assert rolling.draws == 720;
        System.out.println("PASS 720 frames, 719 adjacent pairs, 720 luma extractions instead of 1438");

        // Attach unsignaled GPU fence to frame 0 (already retired behind frame 1? Frame 0 was retired without fence, attach fence to slotA seq=2)
        if (!delivered.get(0).closed) {
            // Frame 0 had no GPU fence, so retiring older than frame 1 should close it on next drain
            ring.drainRetiringSlots(false);
        }
        if (!delivered.get(0).closed) throw new AssertionError("frame 0 without fence should have closed");

        ring.markSlotSampledByGpu(sel.slotA); // seq=2 now has an unsignaled GPU fence!
        // Advance to pair [2..3] so seq=2 (index 1) is retired, verify it stays open while fence is unsignaled!
        long targetMediaNs2 = 104_167_000L;
        long vsyncNs2 = baseReleaseNs + targetMediaNs2 + leadNs - 2L * vsyncPeriodNs;
        warm = ring.pairForPrewarm(vsyncNs2, vsyncPeriodNs, 1f, 0L);
        assert warm.slotA == b && warm.slotB == c && sel.slotA == a && sel.slotB == b;
        VfiFrameRing.Selection sel2 = ring.selectForDisplay(vsyncNs2, vsyncPeriodNs, 1.0f, 0L, true);
        ring.drainRetiringSlots(false);
        if (delivered.get(1).closed) {
            throw new AssertionError("frame 1 closed BEFORE its GPU fence signaled!");
        }
        // Now signal all GPU fences and verify immediate cleanup!
        unsignaledFences.clear();
        ring.drainRetiringSlots(false);
        if (!delivered.get(1).closed) {
            throw new AssertionError("frame 1 failed to close after GPU fence signaled!");
        }

        // 3. Verify 72Hz (24x3 = 13.889ms) strict 1:1 VSync delivery advances monotonically on every tick without skipping
        long pts4 = 4L * periodUs;
        long rel4 = baseReleaseNs + pts4 * 1000L;
        input.meta.put(rel4, new long[] { pts4, rel4, 0L });
        Image img4 = new Image(1920, 1088, rel4, new Rect(0, 0, 1920, 1080));
        delivered.add(img4);
        ImageReader.last.push(img4);

        long vsync72PeriodNs = 13_888_889L;
        ring.setRequestedMode(VfiFrameRing.MODE_72HZ);
        long vsync72Start = baseReleaseNs + 125_001_000L + leadNs - 2L * vsync72PeriodNs;
        warm = ring.pairForPrewarm(vsync72Start, vsync72PeriodNs, 1f, 0L);
        assert warm != null && warm.slotA.seq == 4 && warm.slotB.seq == 5;
        VfiFrameRing.Selection s72k = ring.selectForDisplay(vsync72Start, vsync72PeriodNs, 1.0f, 0L, true);
        if (s72k == null || s72k.interpolate) {
            throw new AssertionError("72Hz tick 0/3 at exact keyframe PTS must snap cleanly");
        }
        VfiFrameRing.Selection s72a = ring.selectForDisplay(vsync72Start + vsync72PeriodNs, vsync72PeriodNs, 1.0f, 0L, true);
        if (s72a == null || !s72a.interpolate || Math.abs(s72a.phase - (1f / 3f)) > 0.05f) {
            throw new AssertionError("72Hz tick 1/3 must synthesize phase ~0.333, got " + (s72a != null ? s72a.phase : -1f));
        }
        VfiFrameRing.Selection s72b = ring.selectForDisplay(vsync72Start + 2L * vsync72PeriodNs, vsync72PeriodNs, 1.0f, 0L, true);
        if (s72b == null || !s72b.interpolate || Math.abs(s72b.phase - (2f / 3f)) > 0.05f) {
            throw new AssertionError("72Hz tick 2/3 must synthesize phase ~0.667, got " + (s72b != null ? s72b.phase : -1f));
        }

        // 4. Verify 2-stage GPU budget circuit breaker (Full -> 72Hz -> native fallback) & anti-oscillation lock
        ring.setRequestedMode(VfiFrameRing.MODE_FULL_FPS);
        for (int w = 0; w < 2; w++) {
            for (int k = 0; k < 90; k++) ring.recordRenderTelemetry(12_000_000L, vsyncPeriodNs, vsyncPeriodNs);
        }
        if (ring.effectiveMode() != VfiFrameRing.MODE_72HZ || !ring.isSteppedDownTo72()) {
            throw new AssertionError("expected step-down Full -> 72Hz, got " + ring.effectiveMode());
        }
        // When C# acknowledges step-down by setting requestedMode=MODE_72HZ, stepDown=1 must remain latched (no 90<->72Hz oscillation)
        ring.setRequestedMode(VfiFrameRing.MODE_72HZ);
        if (ring.effectiveMode() != VfiFrameRing.MODE_72HZ || !ring.isSteppedDownTo72()) {
            throw new AssertionError("setRequestedMode(MODE_72HZ) after step-down must preserve stepDown=1 latch");
        }
        for (int w = 0; w < 2; w++) {
            for (int k = 0; k < 90; k++) ring.recordRenderTelemetry(14_500_000L, vsync72PeriodNs, vsync72PeriodNs);
        }
        if (ring.effectiveMode() != VfiFrameRing.MODE_OFF || !ring.isBudgetTripped()) {
            throw new AssertionError("expected circuit breaker trip -> MODE_OFF");
        }
        // Opening a new video Input resets the breaker automatically
        VideoOutput.Input nextInput = new VideoOutput.Input();
        ring.setRequestedMode(VfiFrameRing.MODE_FULL_FPS);
        if (!ring.ensureReader(nextInput, 1280, 720) || ring.effectiveMode() != VfiFrameRing.MODE_FULL_FPS || ring.isBudgetTripped()) {
            throw new AssertionError("new Input owner should reset budget breaker back to MODE_FULL_FPS");
        }

        // A 4K mono movie under pressure keeps interpolating with a smaller intermediate.
        ring.setRequestedMode(VfiFrameRing.MODE_72HZ);
        assert ring.ensureReader(nextInput, 3840, 2160);
        assert ring.synthesisPixelLimit(true) == 3_686_400;
        for (int k = 0; k < 90; k++)
            ring.recordRenderTelemetry(3_000_000L, k < 30 ? vsync72PeriodNs * 2 : vsync72PeriodNs, vsync72PeriodNs);
        assert ring.effectiveMode() == VfiFrameRing.MODE_72HZ && !ring.isBudgetTripped();
        assert ring.synthesisPixelLimit(true) == 2_073_600;
        assert ring.synthesisPixelLimit(false) == 3_686_400;
        for (int k = 0; k < 90; k++) ring.recordRenderTelemetry(3_000_000L, vsync72PeriodNs, vsync72PeriodNs);
        assert ring.synthesisPixelLimit(true) == 2_073_600;
        ring.resetBudgetBreaker();
        assert ring.synthesisPixelLimit(true) == 3_686_400;

        // 5. Verify RVM matting-hold mode on 60fps:
        //    (a) 60fps matting lead is capped comfortably inside the ready-slot window (<= ~81ms on 90Hz)
        //    (b) A 6-frame decode burst never prematurely evicts the actively displayed slotA (preventing stale input.texture flash)
        //    (c) A 7th+ frame still reclaims cleanly so MediaCodec never starves.
        VideoOutput.Input rvmInput = new VideoOutput.Input();
        ring.setRequestedMode(VfiFrameRing.MODE_OFF);
        ring.setMattingHold(true, 130_000_000L);
        assert ring.ensureReader(rvmInput, 1920, 1080);
        long base60Ns = 5_000_000_000L;
        long period60Us = 16_667L;
        List<Image> rvmImgs = new ArrayList<>();
        // Warm up estFrameIntervalUs to ~60fps (16.67ms)
        for (int i = 0; i < 12; i++) {
            long ptsUs = i * period60Us;
            long relNs = base60Ns + ptsUs * 1000L;
            rvmInput.meta.put(relNs, new long[] { ptsUs, relNs, 0L });
            Image img = new Image(1920, 1088, relNs, new Rect(0, 0, 1920, 1080));
            rvmImgs.add(img);
            ImageReader.last.push(img);
            if (i >= 4) {
                long vsync60 = relNs + 50_000_000L - 2L * vsyncPeriodNs;
                ring.selectForDisplay(vsync60, vsyncPeriodNs, 1.0f, 130_000_000L, true);
            }
        }
        // Now select the earliest buffered slot as displayed, then push frames up to 6 ready slots.
        VfiFrameRing.Selection rvmSel = ring.selectForDisplay(base60Ns + 11L * period60Us * 1000L - 2L * vsyncPeriodNs, vsyncPeriodNs, 1.0f, 130_000_000L, true);
        if (rvmSel == null || rvmSel.slotA == null) throw new AssertionError("expected RVM matting selection");
        if (rvmSel.audioLeadMs > 90) {
            throw new AssertionError("60fps RVM matting lead must stay inside ready-slot window, got " + rvmSel.audioLeadMs + "ms");
        }
        VfiFrameRing.Slot pinnedSlot = rvmSel.slotA;
        long pinnedSeq = pinnedSlot.seq;
        // Push 1 extra frame so ready count reaches 6 while pinnedSlot is the oldest -> pinnedSlot MUST stay SLOT_READY!
        for (int extra = 12; extra < 18; extra++) {
            long ptsUs = extra * period60Us;
            long relNs = base60Ns + ptsUs * 1000L;
            rvmInput.meta.put(relNs, new long[] { ptsUs, relNs, 0L });
            Image img = new Image(1920, 1088, relNs, new Rect(0, 0, 1920, 1080));
            rvmImgs.add(img);
            ImageReader.last.push(img);
            if (extra == 12) {
                if (pinnedSlot.state != VfiFrameRing.SLOT_READY || pinnedSlot.seq != pinnedSeq) {
                    throw new AssertionError("6-slot burst prematurely evicted actively displayed RVM slot!");
                }
            }
        }
        // After 6 additional frames without VSync, ring must still reclaim safely and keep latest frame ready.
        if (ring.latestReadySlot() == null || ring.latestReadySlot().ptsUs != 17L * period60Us) {
            throw new AssertionError("ring failed to reclaim on prolonged burst without VSync");
        }

        // 6. Verify 90fps portrait (2160x3840, 11.11ms interval) + strict ImageReader maxImages enforcement:
        //    (a) estFrameIntervalUs converges to ~11.1ms (not stuck at 41.67ms 24fps!) so matting lead stays <= ~68ms
        //    (b) Even when ALL MAX_IMAGES buffers are occupied with unsignaled GPU fences (triggering real
        //        Android ImageReader IllegalStateException), VfiFrameRing reclaims & re-drains with ZERO deadlock!
        VideoOutput.Input portrait90 = new VideoOutput.Input();
        ring.setRequestedMode(VfiFrameRing.MODE_OFF);
        ring.setMattingHold(true, 120_000_000L);
        assert ring.ensureReader(portrait90, 2160, 3840);
        ImageReader.last.enforceMaxImages = true;
        long base90Ns = 9_000_000_000L;
        long period90Us = 11_111L;
        List<Image> p90Imgs = new ArrayList<>();
        for (int i = 0; i < 30; i++) {
            long ptsUs = i * period90Us;
            long relNs = base90Ns + ptsUs * 1000L;
            portrait90.meta.put(relNs, new long[] { ptsUs, relNs, 0L });
            Image img = new Image(2160, 3840, relNs, new Rect(0, 0, 2160, 3840));
            p90Imgs.add(img);
            ImageReader.last.push(img);
            // Attach unsignaled GPU fences on every frame for first 18 frames to simulate heavy GPU load
            // that saturates MAX_IMAGES with retiring slots.
            VfiFrameRing.Slot latestP90 = ring.latestReadySlot();
            if (latestP90 != null && i < 18) {
                ring.markSlotSampledByGpu(latestP90);
                if (latestP90.image != null) latestP90.image.activeFence = latestP90.gpuFence;
            }
            if (i < 18) Handler.runDelayedTasks();
            if (i == 18) {
                unsignaledFences.clear();
                Handler.runDelayedTasks();
            }
            long vs90 = relNs + 40_000_000L - 2L * vsyncPeriodNs;
            VfiFrameRing.Selection sel90 = ring.selectForDisplay(vs90, vsyncPeriodNs, 1.0f, 120_000_000L, true);
            if (i == 29) {
                if (sel90 == null || sel90.audioLeadMs > 72) {
                    throw new AssertionError("90fps portrait matting lead must converge inside 90fps window (<=72ms), got "
                        + (sel90 != null ? sel90.audioLeadMs : -1) + "ms");
                }
            }
        }
        int p90Hits = ImageReader.last.maxImagesHits;
        if (p90Hits == 0) {
            throw new AssertionError("test did not exercise maxImages IllegalStateException recovery path");
        }
        if (ring.latestReadySlot() == null || ring.latestReadySlot().ptsUs != 29L * period90Us) {
            throw new AssertionError("90fps portrait ring deadlocked after maxImages saturation! latestPts="
                + (ring.latestReadySlot() != null ? ring.latestReadySlot().ptsUs : -1L));
        }

        // 6b. Verify Seek flushFrames() retires ready slots without destroying unsignaled GPU fences.
        VfiFrameRing.Slot preSeek = ring.latestReadySlot();
        if (preSeek == null) throw new AssertionError("expected ready slot before seek");
        ring.markSlotSampledByGpu(preSeek);
        if (preSeek.image != null) preSeek.image.activeFence = preSeek.gpuFence;
        Image preSeekImg = preSeek.image;
        ring.flushFrames();
        if (ring.hasReadyFrames()) throw new AssertionError("flushFrames must retire all ready slots");
        if (preSeekImg != null && preSeekImg.closed) {
            throw new AssertionError("flushFrames closed fenced Image before GPU completion!");
        }
        unsignaledFences.clear();
        ring.drainRetiringSlots(false);
        if (preSeekImg != null && !preSeekImg.closed) {
            throw new AssertionError("retired seek Image failed to close after GPU fence signaled!");
        }

        // 7. Verify ImageReader is NEVER closed mid-MediaCodec.flush() when owner.live flips false on main thread:
        //    (a) teardown path (releaseReaderAndSlots(false, true)) keeps reader open & draining until main Looper runs;
        //    (b) owner-switch path (ensureReader with dead prevOwner) defers old reader close until flushPendingClosesAfterMainSwap + main Looper.
        VideoOutput.Input dyingVrOwner = new VideoOutput.Input();
        ring.setRequestedMode(VfiFrameRing.MODE_OFF);
        ring.setMattingHold(true, 100_000_000L);
        assert ring.ensureReader(dyingVrOwner, 3840, 1920);
        ImageReader vrReader1 = ImageReader.last;
        // Simulate PlayerAPI.release(slot) on main thread: sets live=false before synchronous ExoPlayer.release() finishes.
        dyingVrOwner.live = false;
        Handler.deferMainPosts = true;
        try {
            ring.releaseReaderAndSlots(false, true);
            if (vrReader1.closed || vrReader1.surf.released) {
                throw new AssertionError("ImageReader closed synchronously while main thread ExoPlayer.release() was still flushing!");
            }
            Image inFlight = new Image(3840, 1920, 10_000_000_000L, new Rect(0, 0, 3840, 1920));
            vrReader1.push(inFlight);
            if (!inFlight.closed) {
                throw new AssertionError("Detached reader failed to drain in-flight MediaCodec frame before close");
            }
            Handler.drainMainQueue();
            if (!vrReader1.closed || !vrReader1.surf.released) {
                throw new AssertionError("ImageReader did not close after main Looper finished ExoPlayer.release()");
            }

            // (b) ensureReader switching away from a dying owner whose live just flipped false on main.
            VideoOutput.Input dyingOwner2 = new VideoOutput.Input();
            assert ring.ensureReader(dyingOwner2, 3840, 1920);
            ImageReader vrReader2 = ImageReader.last;
            dyingOwner2.live = false;
            VideoOutput.Input nextOwner = new VideoOutput.Input();
            assert ring.ensureReader(nextOwner, 1920, 1080);
            if (vrReader2.closed || vrReader2.surf.released) {
                throw new AssertionError("ensureReader closed previous dying owner's ImageReader before main Looper flush!");
            }
            ring.flushPendingClosesAfterMainSwap();
            if (vrReader2.closed) {
                throw new AssertionError("flushPendingClosesAfterMainSwap bypassed main Looper deferral!");
            }
            Handler.drainMainQueue();
            if (!vrReader2.closed || !vrReader2.surf.released) {
                throw new AssertionError("Deferred ensureReader close did not run after main Looper drained");
            }
        } finally {
            Handler.deferMainPosts = false;
            Handler.drainMainQueue();
        }

        // 8. Verify non-1x playback speed (2.0x and 0.5x) keeps VfiFrameRing clock smooth with ZERO jumps
        for (float speed : new float[] { 2.0f, 0.5f }) {
            VideoOutput.Input spdInput = new VideoOutput.Input();
            ring.setRequestedMode(VfiFrameRing.MODE_OFF);
            ring.setMattingHold(true, 60_000_000L);
            ring.setPlaybackSpeed(speed);
            assert ring.ensureReader(spdInput, 1920, 1080);
            long spdBaseNs = (speed > 1f) ? 20_000_000_000L : 40_000_000_000L;
            long spdPeriodUs = 41_667L;
            long lastSelPts = -1L;
            int totalFrames = 60;
            int nextIngest = 0;
            long totalWallNs = Math.round(totalFrames * spdPeriodUs * 1000.0 / speed);
            for (long tNs = 0L; tNs <= totalWallNs; tNs += vsyncPeriodNs) {
                long wallNowNs = spdBaseNs + tNs;
                while (nextIngest < totalFrames) {
                    long fPtsUs = nextIngest * spdPeriodUs;
                    long fRelNs = spdBaseNs + Math.round(fPtsUs * 1000.0 / speed);
                    if (fRelNs > wallNowNs) break;
                    spdInput.meta.put(fRelNs, new long[] { fPtsUs, fRelNs, 0L });
                    Image img = new Image(1920, 1080, fRelNs, new Rect(0, 0, 1920, 1080));
                    ImageReader.last.push(img);
                    nextIngest++;
                }
                VfiFrameRing.Selection selSpd = ring.selectForDisplay(wallNowNs, vsyncPeriodNs, speed, 60_000_000L, true);
                if (selSpd != null && selSpd.slotA != null) {
                    long pts = selSpd.slotA.ptsUs;
                    if (lastSelPts >= 0L) {
                        if (pts < lastSelPts) {
                            throw new AssertionError("Non-monotonic PTS at speed=" + speed + ": " + pts + " < " + lastSelPts);
                        }
                        if (pts - lastSelPts > spdPeriodUs * 2L) {
                            throw new AssertionError("Clock snap/jump at speed=" + speed + ": " + lastSelPts + " -> " + pts);
                        }
                    }
                    lastSelPts = pts;
                }
            }
            if (lastSelPts < (totalFrames - 8L) * spdPeriodUs) {
                throw new AssertionError("Playback stalled at speed=" + speed + ": lastSelPts=" + lastSelPts);
            }
        }
        ring.setPlaybackSpeed(1.0f);

        // 9. Verify teardown with an unsignaled GPU fence calls finishGpu() BEFORE closing Image (zero premature closes)
        VideoOutput.Input fencedTeardown = new VideoOutput.Input();
        ring.setRequestedMode(VfiFrameRing.MODE_OFF);
        ring.setMattingHold(true, 60_000_000L);
        assert ring.ensureReader(fencedTeardown, 1920, 1080);
        long tdNs = 60_000_000_000L;
        fencedTeardown.meta.put(tdNs, new long[] { 0L, tdNs, 0L });
        Image tdImg = new Image(1920, 1080, tdNs, new Rect(0, 0, 1920, 1080));
        ImageReader.last.push(tdImg);
        VfiFrameRing.Slot tdSlot = ring.latestReadySlot();
        if (tdSlot == null) throw new AssertionError("expected ready slot for teardown fence test");
        ring.markSlotSampledByGpu(tdSlot);
        tdImg.activeFence = tdSlot.gpuFence;
        int finishesBefore = finishCalls[0];
        ring.releaseReaderAndSlots(false, false);
        if (finishCalls[0] <= finishesBefore) {
            throw new AssertionError("detachReaderAndSlots must call finishGpu() when GPU fence times out");
        }
        if (!tdImg.closed) {
            throw new AssertionError("teardown Image was not closed after finishGpu()");
        }

        ring.close();
        if (!liveEglImages.isEmpty()) throw new AssertionError("leaked EGLImages: " + liveEglImages.size());
        for (Image img : delivered) {
            if (!img.closed || !img.hb.closed) throw new AssertionError("leaked Image/HardwareBuffer on close");
        }
        for (Image img : rvmImgs) {
            if (!img.closed || !img.hb.closed) throw new AssertionError("leaked RVM Image/HardwareBuffer on close");
        }
        for (Image img : p90Imgs) {
            if (!img.closed || !img.hb.closed) throw new AssertionError("leaked 90fps portrait Image/HardwareBuffer on close");
        }
        if (prematureFenceCloses != 0) {
            throw new AssertionError("Closed " + prematureFenceCloses + " Image(s) while GPU fence was still unsignaled!");
        }
        System.out.println("PASS VfiFrameRing zero-copy lifecycle, fence safety, 1:1 90Hz/72Hz VSync phase, non-oscillating 2-stage breaker, RVM 60fps burst protection, and 90fps portrait maxImages deadlock recovery (hits=" + p90Hits + ")");
    }
}
""",
            encoding="utf-8",
        )
        subprocess.check_call([str(javac), str(harness)], cwd=str(work))
        subprocess.check_call([str(java), "-ea", "VfiRingHarness"], cwd=str(work))
        return 0
    finally:
        cmd = (
            "Add-Type -AssemblyName Microsoft.VisualBasic; "
            "[Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory("
            f"'{work}', 'OnlyErrorDialogs', 'SendToRecycleBin')"
        )
        subprocess.run(["pwsh", "-NoProfile", "-Command", cmd], check=False)


if __name__ == "__main__":
    sys.exit(main())
