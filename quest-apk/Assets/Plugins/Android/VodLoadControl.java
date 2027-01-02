package com.abplayer.xr;

import android.net.Uri;
import android.os.SystemClock;
import android.util.Log;
import androidx.media3.common.C;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.common.util.Util;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSpec;
import androidx.media3.datasource.HttpDataSource;
import androidx.media3.datasource.TransferListener;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.upstream.DefaultAllocator;
import java.net.ConnectException;
import java.net.NoRouteToHostException;
import java.net.SocketTimeoutException;
import java.net.UnknownHostException;
import java.security.cert.CertificateException;
import java.util.Locale;
import java.util.function.IntUnaryOperator;
import java.util.function.LongSupplier;
import javax.net.ssl.SSLException;
import okhttp3.HttpUrl;

/** One per decoder. Media3 calls the load decisions on its playback thread. */
final class VodLoadControl extends DefaultLoadControl {
    static final int MIN_MS = 25_000;
    static final int MAX_MS = 45_000;
    private static final int MIB = 1024 * 1024;
    private static final int MAX_BYTES = 320 * MIB;
    private static final int FIRST_RECOVERY_MS = 5_000;
    private static final int REPEAT_WINDOW_MS = 60_000;
    private final DefaultAllocator pool;
    private final IntUnaryOperator capacity;
    private final long declaredBps;
    private final int startMs;
    private int targetBytes;
    private long measuredBps;
    private int refillMs = MIN_MS, fillMs = MAX_MS;
    private long previousUs = C.TIME_UNSET, previousReserveMs, healthyMs, drainingMs;
    private boolean loading;
    private float previousSpeed;
    private long lastBudgetNs;
    private int lastAllocation;
    // The video loader reads only this hint. All decisions stay on the playback thread.
    volatile long slowDemandBps;
    private boolean standby;
    private long lastStallMs = C.TIME_UNSET;
    private int recoveryMs = FIRST_RECOVERY_MS;

    // Reserve actual viewing time for the foreground player, including at high speed.
    // A fully buffered short video or tail needs no more network bandwidth.
    static boolean canPreload(boolean ready, long bufferedMs, long remainingMs, float speed, boolean started) {
        if (!ready || bufferedMs <= 0) return false;
        if (remainingMs > 0 && bufferedMs >= remainingMs) return true;
        return bufferedMs >= (started ? 4_000 : 8_000) * Math.max(1f, speed);
    }

    static boolean applies(String rawUrl, boolean live, boolean seekable) {
        if (live || !seekable || rawUrl == null) return false;
        HttpUrl url = HttpUrl.parse(rawUrl);
        if (url == null) return false;
        // Both the legacy URL and descriptor paths can point at an unfinished PC job or realtime enhance stream.
        String path = url.encodedPath();
        return !path.contains("/api/spatial/media/")
            && !path.contains("/api/spatial/enhance/")
            && !path.endsWith("/compat/index.m3u8");
    }

    VodLoadControl(boolean highBitrate, long declaredBps, boolean standby) {
        this(highBitrate, declaredBps, standby, allocated -> {
            Runtime rt = Runtime.getRuntime();
            return heapLimit(rt.maxMemory(), rt.totalMemory() - rt.freeMemory(), allocated);
        });
    }

    VodLoadControl(boolean highBitrate, long declaredBps, boolean standby, IntUnaryOperator capacity) {
        super(new DefaultAllocator(true, C.DEFAULT_BUFFER_SEGMENT_SIZE), MIN_MS, MAX_MS,
            highBitrate ? 1200 : 1000, FIRST_RECOVERY_MS,
            bytesFor(declaredBps, MAX_MS, 1f), false, 0, false);
        this.pool = (DefaultAllocator) getAllocator();
        this.capacity = capacity;
        this.startMs = highBitrate ? 1200 : 1000;
        this.declaredBps = declaredBps;
        this.targetBytes = bytesFor(declaredBps, MAX_MS, 1f);
        this.standby = standby;
    }

    // Targets are seconds of viewing time. Allow for VBR and multiplexed track skew.
    static int bytesFor(long bps, int ms, float speed) {
        if (bps <= 0) return 96 * MIB;
        return (int) Math.max(16 * MIB, Math.min(MAX_BYTES, bps * (double) ms * speed * 1.125 / 8000));
    }

    static int heapLimit(long max, long used, int allocated) {
        // 'used' includes this allocator, other players and any idle blocks in the pool.
        long room = max - used + allocated - Math.max(48L * MIB, max / 5);
        return (int) Math.max(8 * MIB, Math.min(MAX_BYTES, Math.min(max / 8 * 5, room)));
    }

    private void updateBudget(Parameters p, int allocated, long reserveMs) {
        long now = System.nanoTime();
        if (lastBudgetNs != 0 && now - lastBudgetNs < 1_000_000_000L &&
                Math.abs(allocated - lastAllocation) < 4 * MIB && previousSpeed == p.playbackSpeed &&
                !(lastAllocation < targetBytes && allocated >= targetBytes)) return;
        lastBudgetNs = now;
        lastAllocation = allocated;
        if (allocated > 0 && (reserveMs >= 3000 ||
                (reserveMs >= 400 && allocated >= targetBytes * 3 / 4))) {
            // Allocations cover audio and video. Learn missing/underreported rates from
            // actual queued media, rising immediately and forgetting peaks gradually.
            long observed = allocated * 8_000_000L / p.bufferedDurationUs;
            measuredBps = Math.max(observed, (measuredBps * 7 + observed) / 8);
        }
        int wanted = standby ? 16 * MIB :
            bytesFor(Math.max(declaredBps, measuredBps), fillMs, p.playbackSpeed);
        int cap = capacity.applyAsInt(allocated);
        targetBytes = Math.min(wanted, cap);
        pool.setTargetBufferSize(targetBytes);
        // A lower target can predate consumption. Drop only returned blocks.
        pool.trim();
    }

    private void setReserve(int low, int high) {
        healthyMs = 0;
        if (refillMs == low && fillMs == high) return;
        refillMs = low;
        fillMs = high;
        lastBudgetNs = 0;
        Log.i("PlayerAPI", "vod_reserve refillMs=" + low + " fillMs=" + high);
    }

    private void observe(Parameters p, long reserveMs) {
        // Measure changes over real playout, never count an intentional pause in
        // loading, a seek, or time spent waiting for the first frame as a slow CDN.
        long delta = previousUs == C.TIME_UNSET ? -1 :
            (long) ((p.playbackPositionUs - previousUs) / (1000d * p.playbackSpeed));
        if (!p.playWhenReady || standby || previousSpeed != p.playbackSpeed || delta < 0 || delta > 8000) {
            drainingMs = 0;
            slowDemandBps = 0;
        } else if (delta < 2000) {
            return;
        } else if (loading && previousReserveMs - reserveMs >= delta / 20) {
            drainingMs += delta;
            healthyMs = 0;
            if (fillMs < 50_000) setReserve(45_000, 50_000);
        } else {
            drainingMs = 0;
            healthyMs += delta;
            if (healthyMs >= REPEAT_WINDOW_MS && fillMs > MAX_MS) {
                if (fillMs > 60_000) setReserve(55_000, 60_000);
                else if (fillMs > 50_000) setReserve(45_000, 50_000);
                else setReserve(MIN_MS, MAX_MS);
            }
        }
        previousUs = p.playWhenReady && !standby ? p.playbackPositionUs : C.TIME_UNSET;
        previousReserveMs = reserveMs;
        slowDemandBps = drainingMs >= (reserveMs < 2000 ? 2000 : 4000) && reserveMs < 12_000 ?
            (long) (Math.max(declaredBps, measuredBps) * p.playbackSpeed) : 0;
    }

    @Override public boolean shouldContinueLoading(Parameters p) {
        if (standby && p.playWhenReady) {
            standby = false;
            lastBudgetNs = 0;
        }
        long reserveMs = Util.getPlayoutDurationForMediaDuration(p.bufferedDurationUs, p.playbackSpeed) / 1000;
        int allocated = pool.getTotalBytesAllocated();
        observe(p, reserveMs);
        updateBudget(p, allocated, reserveMs);
        previousSpeed = p.playbackSpeed;
        if (allocated >= targetBytes || reserveMs >= fillMs ||
                (standby && p.bufferedDurationUs >= 2_000_000L)) {
            loading = false;
            drainingMs = slowDemandBps = 0;
        } else if (reserveMs < refillMs) {
            if (!loading && p.playWhenReady && !standby) {
                previousUs = p.playbackPositionUs;
                previousReserveMs = reserveMs;
            }
            loading = true;
        }
        return loading;
    }

    @Override public boolean shouldStartPlayback(Parameters p) {
        if (!p.rebuffering || p.targetLiveOffsetUs != C.TIME_UNSET) {
            lastStallMs = C.TIME_UNSET;
            recoveryMs = FIRST_RECOVERY_MS;
            previousUs = C.TIME_UNSET;
            drainingMs = slowDemandBps = 0;
            if (p.targetLiveOffsetUs != C.TIME_UNSET) return super.shouldStartPlayback(p);
            return pool.getTotalBytesAllocated() >= targetBytes ||
                (standby && p.bufferedDurationUs >= 2_000_000L) ||
                Util.getPlayoutDurationForMediaDuration(p.bufferedDurationUs, p.playbackSpeed) >= startMs * 1000L;
        }
        // The same starvation is polled repeatedly. Only a new Media3 timestamp counts.
        long now = p.lastRebufferRealtimeMs;
        if (now != C.TIME_UNSET && now != lastStallMs) {
            boolean repeated = lastStallMs != C.TIME_UNSET && now > lastStallMs
                && now - lastStallMs <= REPEAT_WINDOW_MS;
            recoveryMs = !repeated ? FIRST_RECOVERY_MS : recoveryMs == FIRST_RECOVERY_MS ? 8000 : 12000;
            lastStallMs = now;
            if (repeated) setReserve(85_000, 90_000);
            else if (fillMs <= 60_000) setReserve(55_000, 60_000);
            if (p.playWhenReady && !standby)
                slowDemandBps = (long) (Math.max(declaredBps, measuredBps) * p.playbackSpeed);
            Log.i("PlayerAPI", "vod_rebuffer posMs=" + p.playbackPositionUs / 1000
                + " bufferedMs=" + p.bufferedDurationUs / 1000 + " recoveryMs=" + recoveryMs
                + " targetMiB=" + targetBytes / MIB + " measuredBps=" + measuredBps);
        }
        // Respect the same byte escape as DefaultLoadControl, especially for high bitrate and 2x.
        return pool.getTotalBytesAllocated() >= targetBytes
            || Util.getPlayoutDurationForMediaDuration(p.bufferedDurationUs, p.playbackSpeed) >= recoveryMs * 1000L;
    }

    /** Immutable snapshot of media byte transfer telemetry for one active playback slot. */
    static final class TransferSnapshot {
        final long bytesPerSec;
        final long totalBytes;
        final long lastByteProgressMs;
        final boolean hasByteMeasurement;
        final boolean connectingSeen;

        TransferSnapshot(long bytesPerSec, long totalBytes, long lastByteProgressMs,
                boolean hasByteMeasurement, boolean connectingSeen) {
            this.bytesPerSec = bytesPerSec;
            this.totalBytes = totalBytes;
            this.lastByteProgressMs = lastByteProgressMs;
            this.hasByteMeasurement = hasByteMeasurement;
            this.connectingSeen = connectingSeen;
        }
    }

    /**
     * Thread-safe 1-second sliding-window media transfer meter.
     * Attached only to media track DataSources (never sidecar subtitles) and filters out
     * non-media metadata/playlist transfers as well as local HTTP cache hits.
     */
    static final class MediaTransferMeter implements TransferListener {
        private static final long BUCKET_MS = 100L;
        private static final int BUCKET_COUNT = 10;

        private final LongSupplier clockMs;
        private final long[] bucketBytes = new long[BUCKET_COUNT];
        private final long[] bucketSlot = new long[BUCKET_COUNT];
        private long totalMediaBytes;
        private long firstByteMs;
        private long lastByteProgressMs;
        private long lastObservedMs;
        private boolean hasByteMeasurement;
        private boolean connectingSeen;
        private int activeTransfers;

        MediaTransferMeter() {
            this(SystemClock::elapsedRealtime);
        }

        MediaTransferMeter(LongSupplier clockMs) {
            this.clockMs = clockMs != null ? clockMs : SystemClock::elapsedRealtime;
            for (int i = 0; i < BUCKET_COUNT; i++) bucketSlot[i] = -1L;
        }

        static boolean isCountableMediaTransfer(DataSpec dataSpec, boolean isNetwork) {
            if (dataSpec == null || dataSpec.uri == null) return isNetwork;
            Uri uri = dataSpec.uri;
            return isCountableMediaTransfer(uri.getScheme(), uri.getPath(), isNetwork);
        }

        static boolean isCountableMediaTransfer(String scheme, String path, boolean isNetwork) {
            boolean isHttp = "http".equalsIgnoreCase(scheme) || "https".equalsIgnoreCase(scheme);
            if (isHttp && !isNetwork) {
                // Ignore local SimpleCache disk reads for HTTP media so speed reflects real network I/O.
                return false;
            }
            if (path != null && !path.isEmpty()) {
                String lower = path.toLowerCase(Locale.ROOT);
                // Media3 SimpleCache shard reads arrive as local file://.../*.exo with isNetwork=false.
                if (!isNetwork && (lower.endsWith(".exo") || lower.contains("/hls_video_cache/"))) {
                    return false;
                }
                if (lower.endsWith(".srt") || lower.endsWith(".vtt") || lower.endsWith(".ass")
                        || lower.endsWith(".ssa") || lower.endsWith(".ttml") || lower.endsWith(".dfxp")
                        || lower.endsWith(".lrc") || lower.endsWith(".m3u8") || lower.endsWith(".mpd")
                        || lower.endsWith(".json") || lower.endsWith(".xml") || lower.endsWith(".bif")
                        || lower.endsWith(".nfo") || lower.endsWith(".jpg") || lower.endsWith(".jpeg")
                        || lower.endsWith(".png") || lower.endsWith(".webp")) {
                    return false;
                }
            }
            return true;
        }

        @Override
        public void onTransferInitializing(DataSource source, DataSpec dataSpec, boolean isNetwork) {
            synchronized (this) {
                connectingSeen = true;
            }
        }

        @Override
        public void onTransferStart(DataSource source, DataSpec dataSpec, boolean isNetwork) {
            synchronized (this) {
                connectingSeen = true;
                activeTransfers++;
            }
        }

        @Override
        public void onBytesTransferred(DataSource source, DataSpec dataSpec, boolean isNetwork, int bytesTransferred) {
            if (bytesTransferred <= 0 || !isCountableMediaTransfer(dataSpec, isNetwork)) return;
            recordCountableBytes(bytesTransferred);
        }

        void onBytesTransferred(String scheme, String path, boolean isNetwork, int bytesTransferred) {
            if (bytesTransferred <= 0 || !isCountableMediaTransfer(scheme, path, isNetwork)) return;
            recordCountableBytes(bytesTransferred);
        }

        private void recordCountableBytes(int bytesTransferred) {
            synchronized (this) {
                long nowMs = clockMs.getAsLong();
                if (lastObservedMs > 0L && nowMs < lastObservedMs) {
                    nowMs = lastObservedMs;
                }
                lastObservedMs = nowMs;
                long slot = nowMs / BUCKET_MS;
                int idx = (int) (slot % BUCKET_COUNT);
                if (idx < 0) idx += BUCKET_COUNT;
                if (bucketSlot[idx] != slot) {
                    bucketSlot[idx] = slot;
                    bucketBytes[idx] = 0L;
                }
                bucketBytes[idx] += bytesTransferred;
                totalMediaBytes += bytesTransferred;
                if (firstByteMs == 0L) firstByteMs = nowMs;
                lastByteProgressMs = nowMs;
                hasByteMeasurement = true;
            }
        }

        @Override
        public void onTransferEnd(DataSource source, DataSpec dataSpec, boolean isNetwork) {
            synchronized (this) {
                if (activeTransfers > 0) activeTransfers--;
            }
        }

        synchronized long getTotalMediaBytes() {
            return totalMediaBytes;
        }

        synchronized TransferSnapshot snapshot(long nowMs) {
            long currentSlot = nowMs / BUCKET_MS;
            long sum = 0L;
            for (int i = 0; i < BUCKET_COUNT; i++) {
                long s = bucketSlot[i];
                if (s >= 0L) {
                    long age = currentSlot - s;
                    if (age >= 0L && age < BUCKET_COUNT) {
                        sum += bucketBytes[i];
                    }
                }
            }
            long bps = 0L;
            if (sum > 0L) {
                if (firstByteMs > 0L && nowMs >= firstByteMs && (nowMs - firstByteMs) < 1000L) {
                    long spanMs = Math.max(250L, nowMs - firstByteMs);
                    bps = (sum * 1000L) / spanMs;
                } else {
                    bps = sum;
                }
            }
            return new TransferSnapshot(bps, totalMediaBytes, lastByteProgressMs, hasByteMeasurement, connectingSeen);
        }
    }

    /**
     * Explicit loading stage, active-flow stall watchdog, and sanitized error classifier
     * for one active playback slot. Runs exclusively on the Android main looper.
     */
    static final class LoadingState {
        static final String STAGE_IDLE = "Idle";
        static final String STAGE_CONNECTING = "Connecting";
        static final String STAGE_READING_MEDIA = "ReadingMedia";
        static final String STAGE_BUFFERING = "Buffering";
        static final String STAGE_READY = "Ready";
        static final String STAGE_ERROR = "Error";

        static final long INITIAL_OPEN_STALL_TIMEOUT_MS = 60_000L;
        static final long REBUFFER_STALL_TIMEOUT_MS = 30_000L;
        static final long ACTIVE_FLOW_RECENT_WINDOW_MS = 5_000L;
        static final long TELEMETRY_MIN_INTERVAL_MS = 250L;

        String stage = STAGE_IDLE;
        long sessionStartMs;
        long waitStartMs;
        long stallAnchorMs;
        long bytesAtWaitStart;
        long readyAtMs;
        boolean isInitialOpen = true;
        boolean everReady;
        boolean everPresented;
        boolean waiting;
        boolean paused;
        boolean timedOut;
        long lastSentMs;
        String lastSentStage = "";
        boolean lastSentPaused;
        String errorCode = "";
        String errorCategory = "";
        String errorDetail = "";

        void beginInitialOpen(long nowMs, long totalBytes, boolean isPaused) {
            sessionStartMs = nowMs;
            waitStartMs = nowMs;
            stallAnchorMs = nowMs;
            bytesAtWaitStart = totalBytes;
            readyAtMs = 0L;
            isInitialOpen = true;
            everReady = false;
            everPresented = false;
            waiting = true;
            paused = isPaused;
            timedOut = false;
            errorCode = "";
            errorCategory = "";
            errorDetail = "";
            stage = STAGE_CONNECTING;
        }

        void markPromotedReady(long nowMs) {
            sessionStartMs = nowMs;
            waitStartMs = nowMs;
            stallAnchorMs = nowMs;
            readyAtMs = nowMs;
            isInitialOpen = false;
            everReady = true;
            everPresented = true;
            waiting = false;
            timedOut = false;
            errorCode = "";
            errorCategory = "";
            errorDetail = "";
            stage = STAGE_READY;
        }

        void onPromotedActive(long nowMs, long totalBytes, int playerState, boolean isPaused) {
            sessionStartMs = nowMs;
            waitStartMs = nowMs;
            stallAnchorMs = nowMs;
            bytesAtWaitStart = totalBytes;
            paused = isPaused;
            timedOut = false;
            errorCode = "";
            errorCategory = "";
            errorDetail = "";
            everPresented = true;
            isInitialOpen = false;
            if (playerState == Player.STATE_READY) {
                everReady = true;
                readyAtMs = nowMs;
                waiting = false;
                stage = STAGE_READY;
            } else {
                everReady = false;
                readyAtMs = 0L;
                waiting = true;
                stage = STAGE_BUFFERING;
            }
        }

        void beginSeek(long nowMs, long totalBytes, boolean isPaused) {
            if (STAGE_ERROR.equals(stage)) return;
            waitStartMs = nowMs;
            stallAnchorMs = nowMs;
            bytesAtWaitStart = totalBytes;
            readyAtMs = 0L;
            isInitialOpen = !everPresented && !everReady;
            waiting = true;
            paused = isPaused;
            timedOut = false;
            stage = STAGE_BUFFERING;
        }

        void onFailoverRestart(long nowMs) {
            if (waiting) {
                stallAnchorMs = nowMs;
                timedOut = false;
            }
        }

        void onBuffering(long nowMs, long totalBytes, boolean isPaused) {
            if (STAGE_ERROR.equals(stage)) return;
            readyAtMs = 0L;
            if (!waiting) {
                waitStartMs = nowMs;
                stallAnchorMs = nowMs;
                bytesAtWaitStart = totalBytes;
                isInitialOpen = !everPresented && !everReady;
                waiting = true;
            }
            paused = isPaused;
            if (!isInitialOpen) {
                stage = STAGE_BUFFERING;
            }
        }

        void onPlayerReady(long nowMs) {
            if (STAGE_ERROR.equals(stage)) return;
            everReady = true;
            if (readyAtMs == 0L) readyAtMs = nowMs;
            if (everPresented) {
                isInitialOpen = false;
                waiting = false;
                stage = STAGE_READY;
            }
        }

        void onFramePresented(long nowMs, boolean playerIsBuffering) {
            if (STAGE_ERROR.equals(stage)) return;
            boolean firstFrame = !everPresented;
            everPresented = true;
            if (!playerIsBuffering) {
                isInitialOpen = false;
                waiting = false;
                stage = STAGE_READY;
            } else if (waiting) {
                // Keep isInitialOpen=true until STATE_READY and treat first frame render as forward progress.
                if (firstFrame) {
                    stallAnchorMs = Math.max(stallAnchorMs, nowMs);
                }
                if (STAGE_CONNECTING.equals(stage) || STAGE_READING_MEDIA.equals(stage)) {
                    stage = STAGE_BUFFERING;
                }
            }
        }

        void onPausedChanged(boolean isPaused, long nowMs) {
            if (this.paused != isPaused) {
                this.paused = isPaused;
                if (waiting) {
                    stallAnchorMs = nowMs;
                }
            }
        }

        void onError(String code, String category, String detail) {
            waiting = false;
            stage = STAGE_ERROR;
            errorCode = code == null ? "" : code;
            errorCategory = (category == null || category.isEmpty()) ? "播放失败" : category;
            errorDetail = (detail == null || detail.isEmpty()) ? "视频加载或播放异常，点播放重试" : detail;
        }

        void onIdle() {
            waiting = false;
            stage = STAGE_IDLE;
        }

        /**
         * Updates stage and evaluates active-flow stall timeout.
         * Returns true iff a new stall timeout was triggered on this tick.
         */
        boolean evaluateAndUpdate(long nowMs, TransferSnapshot xfer, int playerState,
                long bufferedMs, boolean hasVideoFormat, boolean isPaused) {
            paused = isPaused;
            if (STAGE_ERROR.equals(stage) || STAGE_IDLE.equals(stage)) return false;

            if (!waiting) {
                if (playerState == Player.STATE_BUFFERING) {
                    onBuffering(nowMs, xfer.totalBytes, isPaused);
                } else {
                    return false;
                }
            }

            // Audio-only streams or already-ready decoders without pending video frame should not hang in Buffering.
            if (playerState == Player.STATE_READY) {
                if (readyAtMs == 0L) readyAtMs = nowMs;
                if (everPresented || (!hasVideoFormat && nowMs - readyAtMs >= 300L) || (nowMs - readyAtMs >= 1200L)) {
                    isInitialOpen = false;
                    waiting = false;
                    everReady = true;
                    stage = STAGE_READY;
                    return false;
                }
            }

            if (isPaused) {
                // Paused state NEVER triggers stall timeout and preserves full budget on resume.
                stallAnchorMs = nowMs;
            }

            boolean bytesArrivedInWait = xfer.totalBytes > bytesAtWaitStart;
            if (isInitialOpen) {
                if (!bytesArrivedInWait && bufferedMs <= 0L && !hasVideoFormat) {
                    stage = STAGE_CONNECTING;
                } else if (bufferedMs > 0L || hasVideoFormat || everReady) {
                    stage = STAGE_BUFFERING;
                } else {
                    stage = STAGE_READING_MEDIA;
                }
            } else {
                stage = STAGE_BUFFERING;
            }

            boolean hasFlowThisWait = bytesArrivedInWait && xfer.lastByteProgressMs >= waitStartMs;
            long effectiveAnchor = hasFlowThisWait ? Math.max(stallAnchorMs, xfer.lastByteProgressMs) : stallAnchorMs;
            long stalledForMs = Math.max(0L, nowMs - effectiveAnchor);
            long limitMs = isInitialOpen ? INITIAL_OPEN_STALL_TIMEOUT_MS : REBUFFER_STALL_TIMEOUT_MS;
            boolean activelyFlowing = hasFlowThisWait && (nowMs - xfer.lastByteProgressMs) <= ACTIVE_FLOW_RECENT_WINDOW_MS;

            if (!isPaused && !activelyFlowing && stalledForMs >= limitMs && !timedOut) {
                timedOut = true;
                String code = isInitialOpen ? "LOAD_TIMEOUT_INITIAL" : "LOAD_TIMEOUT_REBUFFER";
                String cat = isInitialOpen ? "加载超时" : "缓冲超时";
                String det = isInitialOpen ? "连接媒体超时，请检查网络或重试" : "视频缓冲中断，请检查网络或重试";
                onError(code, cat, det);
                return true;
            }
            return false;
        }

        boolean shouldEmit(long nowMs, boolean force) {
            if (force) return true;
            if (!stage.equals(lastSentStage)) return true;
            if (waiting && paused != lastSentPaused) return true;
            return waiting && (nowMs - lastSentMs) >= TELEMETRY_MIN_INTERVAL_MS;
        }

        String buildTelemetryJson(long nowMs, TransferSnapshot xfer) {
            lastSentMs = nowMs;
            lastSentStage = stage;
            lastSentPaused = paused;

            long elapsedWaitMs = waiting ? Math.max(0L, nowMs - waitStartMs) : 0L;
            boolean bytesArrivedInWait = xfer.totalBytes > bytesAtWaitStart;
            boolean hasFlowThisWait = bytesArrivedInWait && xfer.lastByteProgressMs >= waitStartMs;
            long effectiveAnchor = hasFlowThisWait ? Math.max(stallAnchorMs, xfer.lastByteProgressMs) : stallAnchorMs;
            long stalledForMs = waiting ? Math.max(0L, nowMs - effectiveAnchor) : 0L;
            long limitMs = isInitialOpen ? INITIAL_OPEN_STALL_TIMEOUT_MS : REBUFFER_STALL_TIMEOUT_MS;
            boolean extended = waiting && hasFlowThisWait && elapsedWaitMs >= limitMs;
            long remainingMs = !waiting ? 0L : (paused ? limitMs : Math.max(0L, limitMs - stalledForMs));
            long lastByteAgoMs = xfer.lastByteProgressMs > 0L ? Math.max(0L, nowMs - xfer.lastByteProgressMs) : -1L;
            long lastByteRelMs = xfer.lastByteProgressMs > 0L && sessionStartMs > 0L
                ? Math.max(0L, xfer.lastByteProgressMs - sessionStartMs) : -1L;

            StringBuilder sb = new StringBuilder(256);
            sb.append("{\"stage\":");
            appendJsonString(sb, stage);
            sb.append(",\"elapsedMs\":").append(elapsedWaitMs);
            sb.append(",\"bytesPerSec\":").append(xfer.bytesPerSec);
            sb.append(",\"totalBytes\":").append(xfer.totalBytes);
            sb.append(",\"lastByteMs\":").append(lastByteRelMs);
            sb.append(",\"lastByteAgoMs\":").append(lastByteAgoMs);
            sb.append(",\"hasSpeed\":").append(xfer.hasByteMeasurement);
            sb.append(",\"rebuffer\":").append(!isInitialOpen);
            sb.append(",\"paused\":").append(paused);
            sb.append(",\"extended\":").append(extended);
            sb.append(",\"remainingMs\":").append(remainingMs);
            sb.append(",\"errCode\":");
            appendJsonString(sb, errorCode);
            sb.append(",\"errCat\":");
            appendJsonString(sb, errorCategory);
            sb.append(",\"errDetail\":");
            appendJsonString(sb, errorDetail);
            sb.append('}');
            return sb.toString();
        }

        private static void appendJsonString(StringBuilder sb, String value) {
            sb.append('"');
            if (value != null) {
                for (int i = 0; i < value.length(); i++) {
                    char c = value.charAt(i);
                    switch (c) {
                        case '"': sb.append("\\\""); break;
                        case '\\': sb.append("\\\\"); break;
                        case '\b': sb.append("\\b"); break;
                        case '\f': sb.append("\\f"); break;
                        case '\n': sb.append("\\n"); break;
                        case '\r': sb.append("\\r"); break;
                        case '\t': sb.append("\\t"); break;
                        default:
                            if (c < 0x20) {
                                sb.append(String.format(Locale.ROOT, "\\u%04x", (int) c));
                            } else {
                                sb.append(c);
                            }
                            break;
                    }
                }
            }
            sb.append('"');
        }

        /**
         * Classifies Media3 / network / TLS / decoder errors into sanitized user-readable
         * Chinese category + short detail. Never includes raw Throwable messages or URLs.
         */
        static String[] classifyError(Throwable error, int errorCode, int httpCode) {
            int resolvedHttp = httpCode;
            boolean isSsl = false;
            boolean isDns = false;
            boolean isTimeout = false;
            boolean isConnect = false;

            for (Throwable t = error; t != null; t = t.getCause()) {
                if (resolvedHttp <= 0 && t instanceof HttpDataSource.InvalidResponseCodeException) {
                    resolvedHttp = ((HttpDataSource.InvalidResponseCodeException) t).responseCode;
                }
                if (t instanceof SSLException || t instanceof CertificateException) {
                    isSsl = true;
                } else if (t instanceof UnknownHostException) {
                    isDns = true;
                } else if (t instanceof SocketTimeoutException) {
                    isTimeout = true;
                } else if (t instanceof ConnectException || t instanceof NoRouteToHostException) {
                    isConnect = true;
                }
            }

            if (resolvedHttp >= 400) {
                return classifyHttpStatus(resolvedHttp);
            }
            if (isSsl) {
                return new String[] { "安全连接失败", "HTTPS 证书或 TLS 握手失败，请检查服务器证书与时间" };
            }
            if (isDns) {
                return new String[] { "域名解析失败", "无法解析服务器地址，请检查网络或服务器配置" };
            }
            if (isTimeout || errorCode == PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_TIMEOUT) {
                return new String[] { "网络连接超时", "服务器响应过慢，请检查网络后重试" };
            }
            if (errorCode == PlaybackException.ERROR_CODE_IO_CLEARTEXT_NOT_PERMITTED) {
                return new String[] { "明文连接受限", "服务器未启用 HTTPS，当前网络策略拒绝明文连接" };
            }
            if (isConnect || errorCode == PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED) {
                return new String[] { "网络连接失败", "无法连接到媒体服务器，请检查地址与网络" };
            }
            if (errorCode == PlaybackException.ERROR_CODE_IO_FILE_NOT_FOUND) {
                return new String[] { "文件不存在", "媒体文件未找到或已被移除" };
            }
            if (errorCode == PlaybackException.ERROR_CODE_IO_NO_PERMISSION) {
                return new String[] { "访问受限", "缺少读取该媒体文件的权限" };
            }
            if (errorCode == PlaybackException.ERROR_CODE_IO_INVALID_HTTP_CONTENT_TYPE) {
                return new String[] { "响应格式异常", "服务器未返回有效的视频流数据" };
            }
            if (errorCode >= PlaybackException.ERROR_CODE_PARSING_CONTAINER_MALFORMED
                    && errorCode <= PlaybackException.ERROR_CODE_PARSING_MANIFEST_UNSUPPORTED) {
                return new String[] { "媒体格式不支持", "无法解析该视频封装或播放列表" };
            }
            if (errorCode >= PlaybackException.ERROR_CODE_DECODER_INIT_FAILED
                    && errorCode <= PlaybackException.ERROR_CODE_DECODING_FORMAT_UNSUPPORTED) {
                return new String[] { "视频解码失败", "设备不支持该视频编码或硬件解码异常" };
            }
            if (errorCode >= PlaybackException.ERROR_CODE_AUDIO_TRACK_INIT_FAILED
                    && errorCode <= PlaybackException.ERROR_CODE_AUDIO_TRACK_WRITE_FAILED) {
                return new String[] { "音频输出异常", "音频轨道初始化失败，请切换音轨或重试" };
            }
            if (errorCode >= PlaybackException.ERROR_CODE_DRM_UNSPECIFIED && errorCode < 7000) {
                return new String[] { "内容受版权保护", "当前媒体需要 DRM 授权，暂不支持播放" };
            }
            if (errorCode >= PlaybackException.ERROR_CODE_IO_UNSPECIFIED && errorCode < 3000) {
                return new String[] { "媒体读取失败", "网络或存储读取中断，请重试" };
            }
            return new String[] { "播放失败", "视频读取或解码失败，点播放重试" };
        }

        static String[] classifyHttpStatus(int status) {
            if (status == 401) {
                return new String[] { "认证已失效 (401)", "账号凭据已过期或未授权，请重新登录" };
            }
            if (status == 403) {
                return new String[] { "无访问权限 (403)", "播放链接已过期或无权限访问，请刷新重试" };
            }
            if (status == 404 || status == 410) {
                return new String[] { "资源不存在 (" + status + ")", "媒体文件已被移除或链接已失效" };
            }
            if (status == 429) {
                return new String[] { "请求过于频繁 (429)", "服务器正在限流，请稍后再试" };
            }
            if (status >= 500 && status < 600) {
                return new String[] { "服务器异常 (" + status + ")", "媒体服务器暂时不可用，请稍后重试" };
            }
            return new String[] { "请求失败 (HTTP " + status + ")", "媒体服务器拒绝了当前播放请求" };
        }

        static String[] classifyReasonCode(String reason) {
            if (reason == null || reason.isEmpty()) {
                return new String[] { "播放失败", "视频读取或解码失败，点播放重试" };
            }
            String upper = reason.toUpperCase(Locale.ROOT);
            if (upper.startsWith("LOAD_TIMEOUT_INITIAL")) {
                return new String[] { "加载超时", "连接媒体超时，请检查网络或重试" };
            }
            if (upper.startsWith("LOAD_TIMEOUT_REBUFFER")) {
                return new String[] { "缓冲超时", "视频缓冲中断，请检查网络或重试" };
            }
            if (upper.startsWith("HTTP_")) {
                int end = 5;
                while (end < upper.length() && Character.isDigit(upper.charAt(end))) end++;
                if (end > 5) {
                    try {
                        int code = Integer.parseInt(upper.substring(5, end));
                        if (code >= 400) return classifyHttpStatus(code);
                    } catch (NumberFormatException ignored) { }
                }
            }
            if (upper.contains("SSL") || upper.contains("TLS") || upper.contains("CERT")) {
                return new String[] { "安全连接失败", "HTTPS 证书或 TLS 握手失败" };
            }
            if (upper.contains("TIMEOUT")) {
                return new String[] { "网络连接超时", "服务器响应过慢，请检查网络后重试" };
            }
            if (upper.contains("DECOD")) {
                return new String[] { "视频解码失败", "设备不支持该视频编码或硬件解码异常" };
            }
            if (upper.contains("PARSING")) {
                return new String[] { "媒体格式不支持", "无法解析该视频封装或播放列表" };
            }
            if (upper.contains("INVALIDDESCRIPTOR")) {
                return new String[] { "媒体参数无效", "播放信息异常，请返回重新打开" };
            }
            if (upper.contains("SECURITYEXCEPTION")) {
                return new String[] { "访问受限", "无权限访问该媒体路径" };
            }
            return new String[] { "播放失败", "视频读取或解码失败，点播放重试" };
        }
    }
}
