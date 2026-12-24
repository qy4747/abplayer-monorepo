package com.abplayer.xr;

import android.util.Log;
import androidx.media3.common.C;
import androidx.media3.common.util.Util;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.upstream.DefaultAllocator;
import java.util.function.IntUnaryOperator;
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
}
