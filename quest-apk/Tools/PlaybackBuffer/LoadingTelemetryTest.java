package com.abplayer.xr;

import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import java.net.SocketTimeoutException;
import java.net.UnknownHostException;
import javax.net.ssl.SSLHandshakeException;

/**
 * Offline JVM tests exercising production VodLoadControl.MediaTransferMeter and
 * VodLoadControl.LoadingState (spare promotion, first-frame-while-buffering,
 * active-flow extension, pause/resume, cache-hit exclusion, and monotonic clock).
 */
public final class LoadingTelemetryTest {
    private static void testCacheHitAndMetadataExclusion() {
        long[] clock = { 10_000L };
        VodLoadControl.MediaTransferMeter meter = new VodLoadControl.MediaTransferMeter(() -> clock[0]);

        // Local SimpleCache .exo shard reads MUST be excluded.
        assert !VodLoadControl.MediaTransferMeter.isCountableMediaTransfer(
            "file", "/data/user/0/com.abplayer/cache/hls_video_cache/12.0.1700000.v3.exo", false);
        assert !VodLoadControl.MediaTransferMeter.isCountableMediaTransfer(
            "file", "/storage/emulated/0/any/cache/segment.exo", false);
        // Non-network HTTP hits, subtitles, manifests, BIF, thumbnails MUST be excluded.
        assert !VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("https", "/video/stream.mp4", false);
        assert !VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("https", "/sub/en.vtt", true);
        assert !VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("https", "/live/index.m3u8", true);
        assert !VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("https", "/item/index.bif", true);
        assert !VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("https", "/thumb/0.jpg", true);

        // Real network media streams (even if path contains .exo or /hls_video_cache/) and direct local video MUST be counted.
        assert VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("https", "/Videos/123/stream.mkv", true);
        assert VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("https", "/hls_video_cache/movie.mp4", true);
        assert VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("https", "/files/video.exo", true);
        assert VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("file", "/storage/emulated/0/Movies/demo.mp4", false);
        assert VodLoadControl.MediaTransferMeter.isCountableMediaTransfer("content", "/media/external/video/42", false);

        // Excluded transfers do not advance totalBytes or lastByteProgressMs.
        meter.onBytesTransferred("file", "/data/user/0/app/cache/hls_video_cache/1.0.v3.exo", false, 262_144);
        meter.onBytesTransferred("https", "/live/master.m3u8", true, 4096);
        VodLoadControl.TransferSnapshot empty = meter.snapshot(clock[0]);
        assert empty.totalBytes == 0L : "cache/manifest polluted totalBytes";
        assert empty.lastByteProgressMs == 0L : "cache/manifest polluted lastByteProgressMs";
        assert !empty.hasByteMeasurement;

        // Real network bytes are measured accurately in 1s sliding window.
        for (int i = 0; i <= 10; i++) {
            clock[0] = 10_000L + i * 100L;
            meter.onBytesTransferred("https", "/Videos/123/stream.mkv", true, 102_400);
        }
        VodLoadControl.TransferSnapshot steady = meter.snapshot(11_050L);
        assert steady.totalBytes == 1_126_400L;
        assert steady.bytesPerSec == 1_024_000L : "expected 1024000 got " + steady.bytesPerSec;
        assert steady.hasByteMeasurement;
        assert steady.lastByteProgressMs == 11_000L;

        // Monotonic clock guard inside lock: clock regression cannot move lastByteProgressMs backward.
        clock[0] = 10_200L;
        meter.onBytesTransferred("https", "/Videos/123/stream.mkv", true, 1024);
        VodLoadControl.TransferSnapshot afterRegression = meter.snapshot(11_050L);
        assert afterRegression.lastByteProgressMs == 11_000L : "clock regression moved lastByteProgressMs backward";

        // After >1000ms silence, bytesPerSec drops to 0 while hasByteMeasurement stays true.
        VodLoadControl.TransferSnapshot stalled = meter.snapshot(12_200L);
        assert stalled.bytesPerSec == 0L;
        assert stalled.hasByteMeasurement;
    }

    private static void testSparePromotionWhileBufferingHasWatchdog() {
        long[] clock = { 50_000L };
        VodLoadControl.MediaTransferMeter meter = new VodLoadControl.MediaTransferMeter(() -> clock[0]);
        // Pre-promotion spare downloaded 2 MiB while warming up.
        meter.onBytesTransferred("https", "/Videos/456/stream.mp4", true, 2_097_152);

        VodLoadControl.LoadingState loading = new VodLoadControl.LoadingState();
        // Promote spare to active while ExoPlayer is STATE_BUFFERING.
        clock[0] = 60_000L;
        loading.onPromotedActive(clock[0], meter.getTotalMediaBytes(), Player.STATE_BUFFERING, false);
        assert VodLoadControl.LoadingState.STAGE_BUFFERING.equals(loading.stage);
        assert loading.waiting;
        assert !loading.isInitialOpen;

        // Frame presentation while still buffering keeps buffering watchdog alive.
        loading.onFramePresented(60_050L, true);
        assert VodLoadControl.LoadingState.STAGE_BUFFERING.equals(loading.stage);
        assert loading.waiting;

        // Pre-promotion bytes (at 50s < 60s) must NOT extend stall timeout; must time out at 60s + 30s = 90s.
        boolean timedOutBefore = loading.evaluateAndUpdate(
            89_999L, meter.snapshot(89_999L), Player.STATE_BUFFERING, 0L, true, false);
        assert !timedOutBefore;

        boolean timedOutAt30s = loading.evaluateAndUpdate(
            90_000L, meter.snapshot(90_000L), Player.STATE_BUFFERING, 0L, true, false);
        assert timedOutAt30s : "promoted buffering spare failed to time out at 30s";
        assert VodLoadControl.LoadingState.STAGE_ERROR.equals(loading.stage);
        assert "LOAD_TIMEOUT_REBUFFER".equals(loading.errorCode);

        // Spare promoted already STATE_READY transitions directly to Ready.
        VodLoadControl.LoadingState readyPromo = new VodLoadControl.LoadingState();
        readyPromo.onPromotedActive(70_000L, 1_000_000L, Player.STATE_READY, false);
        assert VodLoadControl.LoadingState.STAGE_READY.equals(readyPromo.stage);
        assert !readyPromo.waiting;
    }

    private static void testFirstFrameWhileStillBufferingDoesNotPrematurelyTimeout() {
        long[] clock = { 1_000L };
        VodLoadControl.MediaTransferMeter meter = new VodLoadControl.MediaTransferMeter(() -> clock[0]);
        VodLoadControl.LoadingState loading = new VodLoadControl.LoadingState();

        loading.beginInitialOpen(1_000L, 0L, false);
        // Bytes arrive at t = 10_000ms, then network goes quiet for 31s.
        clock[0] = 10_000L;
        meter.onBytesTransferred("https", "/Videos/slow.mkv", true, 524_288);
        assert !loading.evaluateAndUpdate(10_500L, meter.snapshot(10_500L), Player.STATE_BUFFERING, 0L, false, false);
        assert VodLoadControl.LoadingState.STAGE_READING_MEDIA.equals(loading.stage);

        // At t = 41_000ms (31s after last byte), first frame renders while ExoPlayer is STILL STATE_BUFFERING.
        loading.onFramePresented(41_000L, true);
        assert loading.isInitialOpen : "isInitialOpen must remain true until STATE_READY";
        assert VodLoadControl.LoadingState.STAGE_BUFFERING.equals(loading.stage);

        // Must NOT trigger immediate 30s rebuffer timeout!
        boolean timedOutImmediate = loading.evaluateAndUpdate(
            41_100L, meter.snapshot(41_100L), Player.STATE_BUFFERING, 500L, true, false);
        assert !timedOutImmediate : "first frame while still buffering triggered premature 30s timeout";
        assert VodLoadControl.LoadingState.STAGE_BUFFERING.equals(loading.stage);

        // Once STATE_READY arrives, exits initial open into Ready immediately.
        loading.onPlayerReady(42_000L);
        assert VodLoadControl.LoadingState.STAGE_READY.equals(loading.stage);
        assert !loading.isInitialOpen;
        assert !loading.waiting;
    }

    private static void testActiveFlowExtensionAndPauseResume() {
        long[] clock = { 0L };
        VodLoadControl.MediaTransferMeter meter = new VodLoadControl.MediaTransferMeter(() -> clock[0]);
        VodLoadControl.LoadingState loading = new VodLoadControl.LoadingState();
        loading.beginInitialOpen(0L, 0L, false);

        // Slow cloud drive drips bytes every 2s for 90s -> extends past 60s without false timeout.
        for (long t = 2_000L; t <= 90_000L; t += 2_000L) {
            clock[0] = t;
            meter.onBytesTransferred("https", "/cloud/movie.mkv", true, 200_000);
            boolean timedOut = loading.evaluateAndUpdate(
                t + 500L, meter.snapshot(t + 500L), Player.STATE_BUFFERING, 100L, true, false);
            assert !timedOut : "active flow falsely timed out at " + t;
        }
        String json = loading.buildTelemetryJson(90_500L, meter.snapshot(90_500L));
        assert json.contains("\"extended\":true") : "expected extended=true in " + json;
        assert json.contains("\"stage\":\"Buffering\"");
        assert !json.contains("cloud/movie.mkv") : "URL leaked into telemetry JSON";

        // Pausing for 10 minutes NEVER times out, and resuming gets a fresh timeout window.
        loading.onPausedChanged(true, 91_000L);
        assert !loading.evaluateAndUpdate(691_000L, meter.snapshot(691_000L), Player.STATE_BUFFERING, 100L, true, true);
        loading.onPausedChanged(false, 691_000L);
        assert !loading.evaluateAndUpdate(750_999L, meter.snapshot(750_999L), Player.STATE_BUFFERING, 100L, true, false);
        assert loading.evaluateAndUpdate(751_000L, meter.snapshot(751_000L), Player.STATE_BUFFERING, 100L, true, false);
        assert "LOAD_TIMEOUT_INITIAL".equals(loading.errorCode);
    }

    private static void testErrorClassificationSanitized() {
        String[] tls = VodLoadControl.LoadingState.classifyError(
            new SSLHandshakeException("https://secret.nas/a.mp4?token=TOPSECRET"),
            PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED, 0);
        assert "安全连接失败".equals(tls[0]);
        assert !tls[1].contains("TOPSECRET") && !tls[1].contains("secret.nas");

        String[] dns = VodLoadControl.LoadingState.classifyError(
            new UnknownHostException("private.internal.host"),
            PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED, 0);
        assert "域名解析失败".equals(dns[0]);

        String[] timeout = VodLoadControl.LoadingState.classifyError(
            new SocketTimeoutException("read timed out"),
            PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_TIMEOUT, 0);
        assert "网络连接超时".equals(timeout[0]);

        String[] http403 = VodLoadControl.LoadingState.classifyReasonCode("HTTP_403:ERROR_CODE_IO_BAD_HTTP_STATUS");
        assert http403[0].contains("403");
    }

    public static void main(String[] args) {
        testCacheHitAndMetadataExclusion();
        testSparePromotionWhileBufferingHasWatchdog();
        testFirstFrameWhileStillBufferingDoesNotPrematurelyTimeout();
        testActiveFlowExtensionAndPauseResume();
        testErrorClassificationSanitized();
        System.out.println("LoadingTelemetryTest: ALL PASSED");
    }
}
