package com.abplayer.xr;

import androidx.media3.common.C;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.LoadControl.Parameters;
import androidx.media3.exoplayer.upstream.Allocation;
import java.util.ArrayDeque;

public final class VodLoadControlTest {
    private static final int MIB = 1024 * 1024;
    private static final long NONE = C.TIME_UNSET;

    private static Parameters sample(int bufferedMs, long stall, boolean play, float speed) {
        return new Parameters(null, null, null, 0, bufferedMs * 1000L, speed, play, stall != NONE, NONE, stall);
    }

    private static VodLoadControl create(boolean high, boolean standby) {
        VodLoadControl control = new VodLoadControl(high, high ? 60_000_000L : 6_000_000L, standby);
        control.onPrepared(null);
        return control;
    }

    private static void threshold(VodLoadControl control, int ms, long stall) {
        assert !control.shouldStartPlayback(sample(ms - 1, stall, true, 1)) : "early at " + ms;
        assert control.shouldStartPlayback(sample(ms, stall, true, 1)) : "late at " + ms;
    }

    private static void recovery() {
        assert !VodLoadControl.canPreload(false, 20000, 20000, 1, true); // buffering
        assert !VodLoadControl.canPreload(true, 7999, 60000, 1, false);
        assert VodLoadControl.canPreload(true, 8000, 60000, 1, false);
        assert VodLoadControl.canPreload(true, 4000, 60000, 1, true);
        assert !VodLoadControl.canPreload(true, 3999, 60000, 1, true);
        assert !VodLoadControl.canPreload(true, 8000, 60000, 2, false);
        assert VodLoadControl.canPreload(true, 16000, 60000, 2, false);
        assert VodLoadControl.canPreload(true, 700, 700, 2, false); // fully loaded tail
        assert !VodLoadControl.canPreload(true, 700, NONE, 1, false);

        VodLoadControl c = create(false, false);
        threshold(c, 1000, NONE);
        assert c.shouldContinueLoading(sample(0, NONE, true, 1));
        assert c.shouldContinueLoading(sample(30000, NONE, true, 1));
        assert !c.shouldContinueLoading(sample(45000, NONE, true, 1));
        assert !c.shouldContinueLoading(sample(25000, NONE, true, 1));
        assert c.shouldContinueLoading(sample(24999, NONE, true, 1));
        threshold(c, 5000, 10000);
        threshold(c, 5000, 10000); // another poll of the same event
        threshold(c, 8000, 30000);
        threshold(c, 12000, 50000);
        threshold(c, 12000, 70000);
        threshold(c, 5000, 130001); // stable interval
        threshold(c, 1000, NONE); // seek
        threshold(c, 5000, 130002);
        assert !c.shouldStartPlayback(sample(15999, 140000, true, 2));
        assert c.shouldStartPlayback(sample(16000, 140000, true, 2));

        VodLoadControl spare = create(false, true);
        assert spare.shouldContinueLoading(sample(1500, NONE, false, 1));
        assert !spare.shouldContinueLoading(sample(2000, NONE, false, 1));
        assert spare.shouldContinueLoading(sample(2000, NONE, true, 1));
        assert spare.shouldContinueLoading(sample(5000, NONE, false, 1)); // user pause
        threshold(spare, 5000, 140001);

        VodLoadControl high = new VodLoadControl(true, 60_000_000, false, bytes -> 96 * MIB);
        high.onPrepared(null);
        assert high.shouldContinueLoading(sample(0, NONE, true, 1));
        threshold(high, 1200, NONE);
        threshold(high, 5000, 10100);
        threshold(high, 8000, 20100);
        Parameters shortReserve = sample(7500, 30100, true, 1);
        assert !high.shouldStartPlayback(shortReserve);
        Allocation last = null;
        while (high.getAllocator().getTotalBytesAllocated() < 96 * MIB) last = high.getAllocator().allocate();
        assert !high.shouldContinueLoading(shortReserve) && high.shouldStartPlayback(shortReserve);
        high.getAllocator().release(last);
        assert high.shouldContinueLoading(shortReserve);
        high.onReleased(null);
    }

    private static Parameters at(int position, int reserve) {
        return new Parameters(null, null, null, position * 1000L, reserve * 1000L, 1, true, false, NONE, NONE);
    }

    private static void adaptive() {
        assert VodLoadControl.bytesFor(0, 45000, 1) == 96 * MIB;
        assert VodLoadControl.bytesFor(8_000_000, 45000, 1) == 50_625_000;
        assert VodLoadControl.bytesFor(45_000_000, 45000, 1) == 284_765_625;
        assert VodLoadControl.bytesFor(8_000_000, 45000, 2) == 101_250_000;
        assert VodLoadControl.bytesFor(Long.MAX_VALUE, 90000, 3) == 320 * MIB;
        assert VodLoadControl.heapLimit(256L * MIB, 32L * MIB, 0) == 160 * MIB;
        assert VodLoadControl.heapLimit(512L * MIB, 450L * MIB, 100 * MIB) < 64 * MIB;
        assert VodLoadControl.heapLimit(512L * MIB, 32L * MIB, 0) == 320 * MIB;
        VodLoadControl c = create(true, false);
        assert c.shouldContinueLoading(at(0, 13000));
        assert c.shouldContinueLoading(at(2000, 11500));
        assert c.slowDemandBps == 0;
        assert c.shouldContinueLoading(at(4000, 10000));
        assert c.slowDemandBps == 60_000_000;
        assert c.shouldContinueLoading(at(6000, 46000)); // extra reserve after a sustained dip
        assert c.slowDemandBps == 0;
        assert !c.shouldContinueLoading(at(8000, 50000));
        threshold(c, 5000, 10000);
        assert c.shouldContinueLoading(at(9000, 49000));
        assert !c.shouldContinueLoading(at(10000, 60000));
        threshold(c, 8000, 20000);
        assert c.shouldContinueLoading(at(12000, 59000));
        assert !c.shouldContinueLoading(at(14000, 90000));
        for (int t = 16000; t <= 200000; t += 2000) c.shouldContinueLoading(at(t, 30000));
        assert !c.shouldContinueLoading(at(202000, 45000)); // stable again
        assert !c.shouldContinueLoading(at(204000, 43000));
        assert !c.shouldContinueLoading(at(206000, 41000)); // intentional drain is not a failure
        assert c.slowDemandBps == 0;
        assert c.shouldContinueLoading(at(1000, 5000)); // backwards seek
        assert c.slowDemandBps == 0;
        assert c.shouldContinueLoading(sample(6000, NONE, false, 1)); // pause
        assert c.slowDemandBps == 0;
        VodLoadControl speed = create(false, false);
        assert speed.shouldContinueLoading(sample(0, NONE, true, 2));
        assert speed.shouldContinueLoading(sample(89999, NONE, true, 2));
        assert !speed.shouldContinueLoading(sample(90000, NONE, true, 2));
        assert speed.shouldContinueLoading(sample(49999, NONE, true, 2));
        // Heap pressure can fall during the same session. Let queued data play
        // out, then resume with the recovered budget without recreating the player.
        int[] limit = { 32 * MIB };
        VodLoadControl pressure = new VodLoadControl(true, 60_000_000, false, n -> limit[0]);
        pressure.onPrepared(null);
        ArrayDeque<Allocation> held = new ArrayDeque<>();
        while (pressure.getAllocator().getTotalBytesAllocated() < 24 * MIB)
            held.push(pressure.getAllocator().allocate());
        assert pressure.shouldContinueLoading(at(0, 3200));
        limit[0] = 16 * MIB;
        while (pressure.getAllocator().getTotalBytesAllocated() < 28 * MIB)
            held.push(pressure.getAllocator().allocate());
        assert !pressure.shouldContinueLoading(at(100, 3800));
        assert pressure.getAllocator().getTotalBytesAllocated() == 28 * MIB;
        assert pressure.shouldStartPlayback(sample(3800, 10000, true, 1));
        limit[0] = 64 * MIB;
        while (pressure.getAllocator().getTotalBytesAllocated() > 24 * MIB)
            pressure.getAllocator().release(held.pop());
        assert pressure.shouldContinueLoading(at(700, 3200));
        while (!held.isEmpty()) pressure.getAllocator().release(held.pop());
        pressure.onReleased(null);
    }

    // Each step consumes real allocator blocks at the encoded bitrate. The trace
    // delivers 1.5x normally and 0.3x during a dip, or 0.9x throughout.
    private static int simulate(DefaultLoadControl c, int mbps, int start, int end, int normal) {
        return simulate(c, mbps, start, end, normal, false);
    }

    private static int simulate(DefaultLoadControl c, int mbps, int start, int end, int normal, boolean backup) {
        c.onPrepared(null);
        ArrayDeque<Allocation> held = new ArrayDeque<>();
        int reserve = 0, count = 0, position = 0, before = 0, wait = 0;
        long stamp = NONE;
        boolean playing = false;
        int probeAt = -1;
        for (int t = 0; t < 180000; t += 100) {
            if (t == start) before = reserve;
            int block = C.DEFAULT_BUFFER_SEGMENT_SIZE;
            int blocks = (int) ((mbps * 125L * reserve + block - 1) / block);
            while (held.size() > blocks) c.getAllocator().release(held.pop());
            while (held.size() < blocks) held.push(c.getAllocator().allocate());
            Parameters p = new Parameters(null, null, null, position * 1000L, reserve * 1000L,
                1f, true, stamp != NONE, NONE, stamp);
            boolean load = c.shouldContinueLoading(p);
            if (!playing && c.shouldStartPlayback(p)) {
                playing = true;
                stamp = NONE;
            }
            if (backup && probeAt < 0 && ((VodLoadControl)c).slowDemandBps > 0) {
                probeAt = t;
                System.out.printf("slow-CDN trigger after %.1fs, %.1fs left%n", t / 1000d, reserve / 1000d);
                assert count == 0 && reserve > 500 && reserve < 12000;
            }
            // Model a verified 1.5x alternate available 300ms after the hint.
            if (load) reserve += probeAt >= 0 && t >= probeAt + 300 ? 150 :
                t >= start && t < end ? 30 : normal;
            if (playing) {
                position += 100;
                reserve -= 100;
                if (reserve <= 0) {
                    reserve = 0;
                    playing = false;
                    stamp = t;
                    count++;
                }
            } else if (stamp != NONE) wait += 100;
        }
        while (!held.isEmpty()) c.getAllocator().release(held.pop());
        c.onReleased(null);
        if (backup) assert probeAt > 0;
        System.out.printf("%s %dMbps dip=%d normal=%.1fx reserve=%.1fs stalls=%d wait=%.1fs%n",
            c.getClass().getSimpleName(), mbps, start, normal / 100d, before / 1000d, count, wait / 1000d);
        return count;
    }

    private static VodLoadControl simulated(long declaredBps) {
        // Keep the comparison independent of GC timing in the host JVM.
        return new VodLoadControl(declaredBps >= 25_000_000, declaredBps, false,
            n -> VodLoadControl.heapLimit(512L * MIB, 64L * MIB + n, n));
    }

    private static void highRate() {
        for (int mbps : new int[]{30, 60, 80}) {
            DefaultLoadControl old = new DefaultLoadControl.Builder().setBufferDurationsMs(20000, 45000, 1200, 5000)
                .setTargetBufferBytes(96 * MIB).setPrioritizeTimeOverSizeThresholds(false).build();
            int before = simulate(old, mbps, 70000, 95000, 150);
            int after = simulate(simulated(mbps * 1_000_000L), mbps, 70000, 95000, 150);
            assert after == 0 && (mbps < 60 || before > 0);
        }
        assert simulate(simulated(0), 60, 70000, 95000, 150) == 0;
        assert simulate(simulated(2_000_000), 60, 70000, 95000, 150) == 0;
        assert simulate(new VodLoadControl(true, 60_000_000, false, n -> 96 * MIB), 60, 70000, 95000, 150) > 0;
        assert simulate(simulated(60_000_000), 60, 0, 0, 90) > 0;
        assert simulate(simulated(60_000_000), 60, 0, 0, 90, true) == 0;
        assert simulate(simulated(60_000_000), 60, 70000, 160000, 150, true) == 0;
    }

    // Low-bitrate, time-limited VOD. Feed 100 ms samples with a 7 s outage every 35 s.
    private static int stalls(DefaultLoadControl control, int phase, int downloadMs) {
        int buffered = 0, count = 0;
        boolean playing = false;
        long stamp = NONE;
        for (int t = 0; t < 600000; t += 100) {
            if (control.shouldContinueLoading(sample(buffered, stamp, true, 1)) &&
                (t < phase || (t - phase) % 35000 < 28000)) buffered += downloadMs;
            if (!playing && control.shouldStartPlayback(sample(buffered, stamp, true, 1))) {
                playing = true;
                stamp = NONE;
            }
            if (playing && (buffered -= 100) <= 0) {
                buffered = 0;
                playing = false;
                stamp = t;
                count++;
            }
        }
        return count;
    }

    public static void main(String[] args) {
        for (String url : new String[]{"https://cdn/v.m4s", "https://webdav/a b/film.mkv",
                "http://media.local/api/quest/media/id", "https://cdn/movie.m3u8?arg=/api/spatial/media/x"})
            assert VodLoadControl.applies(url, false, true) : url;
        for (String url : new String[]{"file:///video.mp4", "content://file/1",
                "http://pc/api/spatial/media/k/realtime/index.m3u8?rev=1", "http://pc/api/spatial/media/k/index.m3u8",
                "http://pc/api/quest/media/k/compat/index.m3u8?t=3", "", null})
            assert !VodLoadControl.applies(url, false, true) : url;
        assert !VodLoadControl.applies("https://cdn/live", true, true);
        assert !VodLoadControl.applies("http://server/live", false, false);
        recovery();
        adaptive();
        highRate();
        for (int rate : new int[]{300, 150, 110}) {
            int before = 0, after = 0;
            for (int phase = 0; phase < 35000; phase += 1000) {
                DefaultLoadControl baseline = new DefaultLoadControl.Builder()
                    .setBufferDurationsMs(2500, 10000, 800, 2000).setPrioritizeTimeOverSizeThresholds(true).build();
                baseline.onPrepared(null);
                before += stalls(baseline, phase, rate);
                after += stalls(create(false, false), phase, rate);
            }
            System.out.println("35 x 600s, " + rate / 100.0 + "x throughput, stalls " + before + " -> " + after);
            assert before > 0 && after < before;
            assert rate >= 150 ? after == 0 : after > 0;
        }
    }
}
