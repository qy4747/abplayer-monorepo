package com.abplayer.xr;

import android.graphics.PixelFormat;
import android.hardware.HardwareBuffer;
import android.hardware.SyncFence;
import android.media.Image;
import android.media.ImageReader;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.view.Surface;
import java.io.IOException;
import java.time.Duration;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;

/** Targets an RGBA HardwareBuffer allocation that Unity imports into Vulkan for lighting or on-device 3D RGB. */
final class HardwareFrames {
    static final int WIDTH = 1280, HEIGHT = 360, MAX_IMAGES = 10;
    static final int HIGHRES_MAX_IMAGES = 5;
    private static final long FENCE_WAIT_MS = 12L;
    // Serialize the short JNI handoff across readers, including during surface replacement.
    private static final AtomicBoolean SUBMITTING = new AtomicBoolean();

    // One per PICO scene reader. The GL thread counts admission decisions,
    // the fence thread counts publications and Unity consumes tags by id.
    static final class SceneStats {
        int attempts, busy, waitUnity, waitRelease, fenceOverlap, waitImage, waitSubmit, deferred;
        // Acquisition and reporting both hold the reader's monitor.
        long readyUs, drawUs;
        int drawMaxUs, draws;
        int readyMaxUs, images;
        final AtomicInteger timeouts = new AtomicInteger(), rejected = new AtomicInteger();
        final AtomicInteger submitted = new AtomicInteger(), consumed = new AtomicInteger();
        final AtomicInteger fenceUs = new AtomicInteger(), fences = new AtomicInteger();
        private long started = System.nanoTime();

        void report(int width, int height, boolean closing) {
            long now = System.nanoTime();
            long ms = (now - started) / 1_000_000L;
            if (attempts == 0 || (!closing && ms < 3000)) return;
            int waits = fences.getAndSet(0);
            int us = fenceUs.getAndSet(0);
            android.util.Log.i("PicoVideo", "sceneAHB=" + width + "x" + height + " ms=" + ms +
                " attempts=" + attempts + " busy=" + busy + " waitUnity=" + waitUnity +
                " waitRelease=" + waitRelease + " fenceAvgUs=" + us / Math.max(1, waits) +
                " timeout=" + timeouts.getAndSet(0) + " rejected=" + rejected.getAndSet(0) +
                " submitted=" + submitted.getAndSet(0) + " consumed=" + consumed.getAndSet(0) +
                " fenceOverlap=" + fenceOverlap + " waitImage=" + waitImage + " waitSubmit=" + waitSubmit +
                " readyAvgUs=" + readyUs / Math.max(1, images) + " readyMaxUs=" + readyMaxUs +
                " deferred=" + deferred + " drawAvgUs=" + drawUs / Math.max(1, draws) + " drawMaxUs=" + drawMaxUs);
            drawUs = drawMaxUs = draws = 0;
            readyUs = readyMaxUs = images = 0;
            started = now;
            attempts = busy = waitUnity = waitRelease = 0;
            fenceOverlap = waitImage = waitSubmit = deferred = 0;
        }
    }

    final int width;
    final int height;
    final int maxImages;
    final int formatCode;
    final int dataSpace;
    private final ImageReader reader;
    private final PlayerAPI api;
    private final Handler glHandler;
    private final HandlerThread fenceThread;
    private final Handler fenceHandler;
    // One draw before acquisition. On Swan a second unacquired 7680x2160
    // image can keep the driver queued at ~40 ms even after GPU load falls.
    // Only overlap the next draw once the fence thread owns the first image.
    private static final class Draw {
        VideoOutput.Input source;
        long seq, ptsMs, swapNs, startedNs;
        int generation, panoramaVersion, sceneLayout, dv5Mode = -1;
        boolean fullRgb, picoVideo, notifyUnityOnly;
        Runnable onPublished;
        void clear() { source = null; onPublished = null; dv5Mode = -1; }
    }
    private final Draw draw = new Draw();
    private SceneStats sceneStats;
    private boolean publishing, publishingScene;
    private boolean closed;

    HardwareFrames(PlayerAPI api, Handler handler) {
        this(api, handler, WIDTH, HEIGHT, MAX_IMAGES);
    }

    HardwareFrames(PlayerAPI api, Handler handler, int width, int height, int maxImages) {
        this(api, handler, width, height, maxImages, 0, 0, null);
    }

    HardwareFrames(PlayerAPI api, Handler handler, int width, int height, int maxImages,
                   int formatCode, int dataSpace, ImageReader customReader) {
        this.api = api;
        this.glHandler = handler;
        this.width = Math.max(64, width & ~1);
        this.height = Math.max(64, height & ~1);
        this.maxImages = Math.max(3, maxImages);
        this.formatCode = formatCode;
        this.dataSpace = dataSpace;
        this.reader = customReader != null ? customReader : ImageReader.newInstance(
            this.width, this.height, PixelFormat.RGBA_8888,
            this.maxImages, HardwareBuffer.USAGE_GPU_SAMPLED_IMAGE);
        fenceThread = new HandlerThread("ABPlayer fence publish", android.os.Process.THREAD_PRIORITY_DEFAULT);
        fenceThread.start();
        fenceHandler = new Handler(fenceThread.getLooper());
        reader.setOnImageAvailableListener(ignored -> publish(), fenceHandler);
    }

    Surface surface() { return reader.getSurface(); }

    // At 60 fps on a 90 Hz display the short interval is just one VSync.
    // If the previous stereo draw is still owned by ImageReader, leave the
    // next slot queued briefly. Never block GL or queue a second draw.
    synchronized long sceneDelayMs(VideoOutput.Input owner, int generation, long budgetNs) {
        if (closed || owner == null || draw.source != owner || draw.generation != generation ||
                draw.sceneLayout != 1 || !draw.picoVideo || !draw.notifyUnityOnly || budgetNs < 1_000_000L)
            return 0L;
        sceneStats.deferred++;
        return Math.min(3L, budgetNs / 1_000_000L);
    }

    synchronized boolean begin(VideoOutput.Input frame, long frameSeq, long mediaMs, int generation,
                               boolean fullRgb, boolean notifyUnityOnly, boolean picoVideo, int panoramaVersion,
                               long flatSwapNs, int sceneLayout, Runnable onPublished) {
        return begin(frame, frameSeq, mediaMs, generation, fullRgb, notifyUnityOnly, picoVideo, panoramaVersion,
            flatSwapNs, sceneLayout, -1, onPublished);
    }

    synchronized boolean begin(VideoOutput.Input frame, long frameSeq, long mediaMs, int generation,
                               boolean fullRgb, boolean notifyUnityOnly, boolean picoVideo, int panoramaVersion,
                               long flatSwapNs, int sceneLayout, int dv5Mode, Runnable onPublished) {
        if (closed) return false;
        if (sceneLayout >= 0 && sceneStats == null) sceneStats = new SceneStats();
        SceneStats scene = sceneLayout >= 0 ? sceneStats : null;
        if (scene != null) { scene.report(width, height, false); scene.attempts++; }
        if (draw.source != null) {
            if (scene != null) { scene.busy++; scene.waitImage++; }
            return false;
        }
        if ((publishing && (scene == null || !publishingScene)) || SUBMITTING.get()) {
            if (scene != null) { scene.busy++; scene.waitSubmit++; }
            return false;
        }
        int capacity = PlayerAPI.frameCapacity(reader, maxImages, scene, publishing ? 1 : 0);
        if (capacity != PlayerAPI.READY) {
            if (scene != null) {
                if (capacity == PlayerAPI.WAIT_UNITY) scene.waitUnity++;
                else scene.waitRelease++;
            }
            return false;
        }
        if (scene != null && publishing) scene.fenceOverlap++;
        draw.source = frame;
        draw.seq = frameSeq;
        draw.swapNs = flatSwapNs;
        draw.ptsMs = mediaMs;
        draw.generation = generation;
        draw.panoramaVersion = panoramaVersion;
        draw.sceneLayout = sceneLayout;
        draw.dv5Mode = dv5Mode;
        draw.fullRgb = fullRgb;
        draw.picoVideo = picoVideo;
        draw.notifyUnityOnly = notifyUnityOnly;
        draw.onPublished = onPublished;
        draw.startedNs = scene == null ? 0L : System.nanoTime();
        return true;
    }

    synchronized void cancelDraw() { draw.clear(); }

    synchronized void beforeSceneSwap(long startSwapNs) {
        if (draw.source == null || draw.sceneLayout < 0) return;
        int us = (int)Math.min(10000000L, (startSwapNs - draw.startedNs) / 1000L);
        sceneStats.drawUs += us;
        sceneStats.drawMaxUs = Math.max(sceneStats.drawMaxUs, us);
        sceneStats.draws++;
    }

    private void publish() {
        synchronized (this) { if (closed) return; }
        Image image = null;
        boolean reserved = false;
        boolean handedOff = false;
        SceneStats scene = null;
        try {
            image = reader.acquireNextImage();
            if (image == null) return;
            VideoOutput.Input owner;
            long seq, ptsMs, swapNs;
            int gen, panoramaVersion, sceneLayout, dv5Mode;
            boolean fullRgb, notifyUnityOnly, picoVideo;
            Runnable publishedCb;
            synchronized (this) {
                if (closed || draw.source == null) return;
                owner = draw.source;
                panoramaVersion = draw.panoramaVersion;
                sceneLayout = draw.sceneLayout;
                dv5Mode = draw.dv5Mode;
                scene = sceneLayout >= 0 ? sceneStats : null;
                picoVideo = draw.picoVideo;
                seq = draw.seq;
                swapNs = draw.swapNs;
                ptsMs = draw.ptsMs;
                gen = draw.generation;
                fullRgb = draw.fullRgb;
                notifyUnityOnly = draw.notifyUnityOnly;
                publishedCb = draw.onPublished;
                if (scene != null) {
                    int us = (int)Math.min(10000000L, (System.nanoTime() - draw.startedNs) / 1000L);
                    scene.readyUs += us;
                    scene.readyMaxUs = Math.max(scene.readyMaxUs, us);
                    scene.images++;
                }
                // The image now owns a snapshot. Let GL prepare the next scene
                // frame while this thread waits, without overwriting its tag.
                publishing = true;
                publishingScene = scene != null;
                draw.clear();
            }
            if (!owner.live) return;
            if (Build.VERSION.SDK_INT >= 33) {
                long start = scene != null ? System.nanoTime() : 0L;
                try (SyncFence fence = image.getFence()) {
                    if (fence.isValid() && !fence.await(Duration.ofMillis(picoVideo ? 250L : FENCE_WAIT_MS))) {
                        if (scene != null) scene.timeouts.incrementAndGet();
                        return;
                    }
                }
                if (scene != null) {
                    scene.fenceUs.addAndGet((int)((System.nanoTime() - start) / 1000L));
                    scene.fences.incrementAndGet();
                }
            }
            synchronized (this) {
                if (closed || !owner.live) return;
                if (!SUBMITTING.compareAndSet(false, true)) {
                    if (scene != null) scene.rejected.incrementAndGet();
                    return;
                }
                reserved = true;
            }
            // Fields 4..6 are reserved for panorama generation and the two
            // external-surface timing samples. A scene frame has no such swap.
            String payload;
            if (sceneLayout >= 0) {
                payload = seq + "," + ptsMs + "," + gen + "," + (fullRgb ? 1 : 0) + ",0,-1,-1," + sceneLayout;
            } else if (formatCode != 0 || dv5Mode >= 0) {
                payload = seq + "," + ptsMs + "," + gen + "," + (fullRgb ? 1 : 0) + "," + panoramaVersion + ",-1,-1,-1";
            } else if (panoramaVersion != 0) {
                payload = seq + "," + ptsMs + "," + gen + "," + (fullRgb ? 1 : 0) + "," + panoramaVersion;
            } else {
                payload = seq + "," + ptsMs + "," + gen + "," + (fullRgb ? 1 : 0);
            }
            if (formatCode != 0 || dv5Mode >= 0) {
                payload = payload + "," + formatCode + "," + dv5Mode;
            }
            String tag = owner.tag(payload);
            HardwareBuffer buffer = image.getHardwareBuffer();
            if (buffer == null) {
                if (scene != null) scene.rejected.incrementAndGet();
                return;
            }
            handedOff = true;
            boolean submitted = api.submitBuffer(tag, reader, image, buffer, maxImages,
                swapNs == 0 ? null : owner, swapNs, scene, formatCode);
            if (scene != null) (submitted ? scene.submitted : scene.rejected).incrementAndGet();
            if (submitted && notifyUnityOnly && publishedCb != null) glHandler.post(publishedCb);
        } catch (IOException e) {
            android.util.Log.e("ABPlayerLighting", "Cannot obtain the hardware frame fence", e);
        } finally {
            if (reserved) SUBMITTING.set(false);
            if (image != null && !handedOff) image.close();
            synchronized (this) {
                publishing = publishingScene = false;
            }
        }
    }

    synchronized void close() {
        if (closed) return;
        closed = true;
        if (sceneStats != null) sceneStats.report(width, height, true);
        cancelDraw();
        reader.setOnImageAvailableListener(null, null);
        // A fence wait may still own an image that submitBuffer has not leased yet.
        fenceHandler.post(() -> PlayerAPI.retireReader(reader));
        fenceThread.quitSafely();
    }
}
