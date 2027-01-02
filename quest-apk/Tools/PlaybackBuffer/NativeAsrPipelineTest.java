package com.abplayer.xr;

import android.content.Context;
import com.sun.net.httpserver.HttpServer;
import java.net.InetSocketAddress;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;

/**
 * JVM verification suite for NativeAsrAudioDecoder, NativeAsrJni, and NativeAsrPipeline
 * (executed by Tools/PlaybackBuffer/run-tests.py under JDK 17).
 * Covers:
 *  - 48 kHz stereo -> 16 kHz mono resampling & overflow carry (P2-03)
 *  - Strict origin header filtering (P1-13)
 *  - 13s continuous speech chunked through stateful StreamingVad (P1-01)
 *  - Known durationMs tail EOS reachability within last 500ms (P1-02)
 *  - Immediate pause cancellation, Seek cancellation, and rapid source-switch fence rebinding (P1-03, P1-04)
 *  - Runtime-missing fail-fast without false EOS/completion (P0-01, P1-05)
 */
public final class NativeAsrPipelineTest {
    private static final int SR = 16000;

    private static void testResampleWithOverflowAndHeaderOriginFilter() {
        int srcFrames = 4800; // 100 ms @ 48 kHz -> 1600 samples @ 16 kHz
        ByteBuffer buf = ByteBuffer.allocate(srcFrames * 2 * 2).order(ByteOrder.LITTLE_ENDIAN);
        for (int i = 0; i < srcFrames; i++) {
            buf.putShort((short) 16000);
            buf.putShort((short) 8000);
        }
        buf.flip();
        short[] dst = new short[1000];
        short[] ov = new short[1000];
        int[] ovCount = new int[] { 0 };
        double[] phase = new double[] { 0.0 };
        int out = NativeAsrAudioDecoder.resampleWithOverflow(buf, 2, 48000, false, dst, 0, dst.length, phase, ov, ovCount);
        assert out == 1000 : "expected 1000 primary samples, got " + out;
        assert ovCount[0] == 600 : "expected 600 overflow carry samples, got " + ovCount[0];
        assert Math.abs(dst[100] - 12000) < 30 : "unexpected mono downmix sample: " + dst[100];
        assert Math.abs(ov[100] - 12000) < 30 : "unexpected overflow sample: " + ov[100];

        // Strict origin header filtering (P1-13)
        Map<String, String> hdrs = new LinkedHashMap<>();
        hdrs.put("Authorization", "Bearer secret");
        hdrs.put("Cookie", "sid=123");
        hdrs.put("User-Agent", "ABPlayer");
        Map<String, String> crossOrigin = NativeAsrAudioDecoder.filterHeadersForUrl(
            "https://cdn.other.example/video.mp4", "https://media.home.example/api", true, hdrs);
        assert !crossOrigin.containsKey("Authorization") : "Authorization must be stripped cross-origin";
        assert !crossOrigin.containsKey("Cookie") : "Cookie must be stripped cross-origin";
        assert "ABPlayer".equals(crossOrigin.get("User-Agent")) : "Non-sensitive header must remain";

        Map<String, String> sameOrigin = NativeAsrAudioDecoder.filterHeadersForUrl(
            "https://media.home.example/video.mp4", "https://media.home.example/api", true, hdrs);
        assert "Bearer secret".equals(sameOrigin.get("Authorization")) : "Same-origin auth header must be preserved";
    }

    private static void testStreamingVadContinuous13sChunked() {
        // P1-01 regression: 13s continuous voiced speech + 600ms silence fed in 4s chunks must NOT drop audio!
        int totalSamples = (int) ((13.6 * SR));
        short[] pcm = new short[totalSamples];
        for (int i = 0; i < (int) (13.0 * SR); i++) {
            double sec = i / (double) SR;
            double amp = (sec >= 8.5 && sec < 8.7) ? 0.03 : 0.25;
            pcm[i] = (short) (Math.sin(2.0 * Math.PI * 440.0 * sec) * amp * 32767.0);
        }

        NativeAsrPipeline.StreamingVad vad = new NativeAsrPipeline.StreamingVad();
        List<long[]> emitted = new ArrayList<>();
        int chunkSize = SR * 4; // 4s chunks (shorter than 10s utterance cap!)
        for (int off = 0; off < totalSamples; off += chunkSize) {
            int n = Math.min(chunkSize, totalSamples - off);
            short[] slice = new short[n];
            System.arraycopy(pcm, off, slice, 0, n);
            long startMs = (off * 1000L) / SR;
            boolean last = off + n >= totalSamples;
            vad.push(slice, n, startMs, last, (s, e, data) -> emitted.add(new long[] { s, e, data.length }));
        }
        assert emitted.size() >= 2 : "expected >= 2 utterances from 13s continuous speech, got " + emitted.size();
        assert emitted.get(0)[0] <= 200 : "lost start of continuous speech: startMs=" + emitted.get(0)[0];
        long covered = 0L;
        for (long[] u : emitted) covered += (u[1] - u[0]);
        assert covered >= 12_000L : "chunked streaming VAD dropped audio; coveredMs=" + covered;
    }

    private static void testLookaheadEosPauseSeekAndRapidSourceSwitch() throws Exception {
        final AtomicLong lastSeekTarget = new AtomicLong(-1L);
        final AtomicInteger inferCalls = new AtomicInteger(0);
        final AtomicLong maxDecodedMs = new AtomicLong(0L);
        final long durationMs = 20_000L;

        NativeAsrAudioDecoder.DecoderFactory fakeDecoderFactory = () -> new NativeAsrAudioDecoder.SourceDecoder() {
            private long cursorMs = 0L;

            @Override public void open(Context context, String sourceUrl, Map<String, String> headers) {}

            @Override
            public void seekToMs(long positionMs) {
                cursorMs = Math.max(0L, positionMs);
                lastSeekTarget.set(cursorMs);
            }

            @Override
            public int decodeWindowChunk(short[] dst16kMono, int maxSamples, long targetEndMs,
                                         long[] outTimeBoundsMs, NativeAsrAudioDecoder.CancelProbe cancelProbe) {
                if (cancelProbe != null && cancelProbe.isCancelled()) return 0;
                if (cursorMs >= durationMs) return -1;
                long remainMs = durationMs - cursorMs;
                long stepMs = Math.min(remainMs, targetEndMs > 0L ? Math.max(500L, Math.min(3000L, targetEndMs - cursorMs)) : 3000L);
                int samples = Math.min(maxSamples, (int) ((stepMs * SR) / 1000L));
                for (int i = 0; i < samples; i++) {
                    long relMs = (i * 1000L) / SR;
                    if (relMs >= 200 && relMs < 1100) {
                        double t = i / (double) SR;
                        dst16kMono[i] = (short) (Math.sin(2.0 * Math.PI * 440.0 * t) * 10000.0);
                    } else {
                        dst16kMono[i] = 0;
                    }
                }
                outTimeBoundsMs[0] = cursorMs;
                cursorMs += (samples * 1000L) / SR;
                outTimeBoundsMs[1] = cursorMs;
                if (cursorMs > maxDecodedMs.get()) maxDecodedMs.set(cursorMs);
                return samples;
            }

            @Override public void close() {}
        };

        NativeAsrJni.Backend fakeBackend = new NativeAsrJni.Backend() {
            private volatile int activeFence = 0;

            @Override
            public long createEngine(int engineKind, String modelDir, String languageHint, int numThreads) {
                assert numThreads >= 1 && numThreads <= 3 : "threads must be capped 1..3";
                return 99L;
            }

            @Override public void destroyEngine(long handle) {}

            @Override
            public void cancelGeneration(long handle, int newGeneration) {
                activeFence = newGeneration;
            }

            @Override
            public long[] segmentPcm16(long handle, short[] pcm16, int sampleCount, long streamStartMs, boolean flushEos) {
                return NativeAsrJni.segmentPcm16Java(pcm16, sampleCount, streamStartMs, flushEos);
            }

            @Override
            public NativeAsrJni.RecognitionOutcome recognizeUtterance(long handle, short[] pcm16, int sampleCount, int generation) {
                inferCalls.incrementAndGet();
                if (activeFence != 0 && activeFence != generation) {
                    return NativeAsrJni.RecognitionOutcome.cancelled();
                }
                return NativeAsrJni.RecognitionOutcome.success("zh", "测试字幕-" + generation);
            }

            @Override public String getBackendStatus(long handle) { return "mock_cpu"; }
            @Override public boolean isRuntimeAvailable() { return true; }
        };

        NativeAsrPipeline.setTestFactories(fakeDecoderFactory, fakeBackend);
        try {
            // 1. P1-02 regression: playback at 12_000ms with 10_000ms lookahead on 20_000ms video MUST reach EOS & allInferredEos=true!
            int gen1 = NativeAsrPipeline.startSession(
                null, "file:///mock/video1.mp4", "{}", NativeAsrJni.ENGINE_SENSEVOICE,
                "/mock/model", "auto", 12_000L, durationMs, 10_000, 2);
            assert gen1 > 0 : "startSession must return positive generation";

            long eosDeadline = System.currentTimeMillis() + 3000L;
            String st = "";
            while (System.currentTimeMillis() < eosDeadline) {
                st = NativeAsrPipeline.getStatusJson();
                if (st.contains("\"allInferredEos\":true")) break;
                Thread.sleep(30L);
            }
            assert st.contains("\"allInferredEos\":true") : "expected tail EOS completion on known duration, got " + st;
            String drained1 = NativeAsrPipeline.drainResultsJson(gen1);
            assert drained1.contains("测试字幕-") : "expected cues before EOS, got " + drained1;

            // 2. P1-04 regression: immediate source switch reusing SAME model MUST rebind fence and emit cues (no fence deadlock!).
            int gen2 = NativeAsrPipeline.startSession(
                null, "file:///mock/video2.mp4", "{}", NativeAsrJni.ENGINE_SENSEVOICE,
                "/mock/model", "auto", 0L, 120_000L, 10_000, 2);
            assert gen2 > gen1 : "new source must increment generation";

            String drained2 = "[]";
            long d2Deadline = System.currentTimeMillis() + 3000L;
            while (System.currentTimeMillis() < d2Deadline) {
                drained2 = NativeAsrPipeline.drainResultsJson(gen2);
                if (drained2.contains("测试字幕-")) break;
                Thread.sleep(30L);
            }
            assert drained2.contains("\"gen\":" + gen2) : "reused engine after source switch failed to emit cues: " + drained2;

            // 3. P1-03 & P1-A regression: notifyPause immediately cancels queued work and marks paused;
            // resuming later at 22_000ms MUST reset inferredSegmentStartMs to 20_500ms so skipped audio is never marked covered!
            int pauseEpoch = NativeAsrPipeline.notifyPause(gen2);
            assert pauseEpoch > 0 : "notifyPause must advance epoch";
            Thread.sleep(80L);
            String pauseStatus = NativeAsrPipeline.getStatusJson();
            assert pauseStatus.contains("\"paused\"") : "expected paused status, got " + pauseStatus;

            NativeAsrPipeline.updatePlaybackClock(gen2, 22_000L, true);
            String resumeStatus = NativeAsrPipeline.getStatusJson();
            assert resumeStatus.contains("\"inferredSegmentStartMs\":20500")
                : "expected resumed inferredSegmentStartMs=20500, got " + resumeStatus;

            // 4. Seek rebuilds from target - 1500ms and discards pre-seek cues.
            int seekEpoch = NativeAsrPipeline.notifySeek(gen2, 10_000L);
            assert seekEpoch > pauseEpoch : "notifySeek must increment seekEpoch";
            long seekDeadline = System.currentTimeMillis() + 3000L;
            String postSeek = "[]";
            while (System.currentTimeMillis() < seekDeadline) {
                postSeek = NativeAsrPipeline.drainResultsJson(gen2);
                if (postSeek.contains("\"seekEpoch\":" + seekEpoch)) break;
                Thread.sleep(30L);
            }
            assert lastSeekTarget.get() == 8_500L : "expected backfill seek target 8500ms, got " + lastSeekTarget.get();
            assert postSeek.contains("\"seekEpoch\":" + seekEpoch) : "expected post-seek cue, got " + postSeek;

            NativeAsrPipeline.stopSession();
            assert "[]".equals(NativeAsrPipeline.drainResultsJson(gen2)) : "stopped generation must drain empty";
        } finally {
            NativeAsrPipeline.stopSession();
            NativeAsrPipeline.setTestFactories(null, null);
        }
    }

    private static void testRuntimeMissingFailsFastWithoutFakeEos() throws Exception {
        NativeAsrAudioDecoder.DecoderFactory emptyDecoder = () -> new NativeAsrAudioDecoder.SourceDecoder() {
            @Override public void open(Context context, String sourceUrl, Map<String, String> headers) {}
            @Override public void seekToMs(long positionMs) {}
            @Override public int decodeWindowChunk(short[] dst, int max, long targetEndMs, long[] bounds, NativeAsrAudioDecoder.CancelProbe p) {
                return -1;
            }
            @Override public void close() {}
        };
        NativeAsrJni.Backend missingBackend = new NativeAsrJni.Backend() {
            @Override public long createEngine(int k, String d, String l, int t) { return 1L; }
            @Override public void destroyEngine(long h) {}
            @Override public void cancelGeneration(long h, int g) {}
            @Override public long[] segmentPcm16(long h, short[] p, int n, long s, boolean f) { return new long[0]; }
            @Override public NativeAsrJni.RecognitionOutcome recognizeUtterance(long h, short[] p, int n, int g) {
                return NativeAsrJni.RecognitionOutcome.runtimeUnavailable("missing");
            }
            @Override public String getBackendStatus(long h) { return "sherpa_runtime_missing"; }
            @Override public boolean isRuntimeAvailable() { return false; }
        };
        NativeAsrPipeline.setTestFactories(emptyDecoder, missingBackend);
        try {
            int gen = NativeAsrPipeline.startSession(
                null, "file:///mock/rt.mp4", "{}", NativeAsrJni.ENGINE_SENSEVOICE,
                "/mock/model", "auto", 0L, 10_000L, 10_000, 2);
            long deadline = System.currentTimeMillis() + 2000L;
            String st = "";
            while (System.currentTimeMillis() < deadline) {
                st = NativeAsrPipeline.getStatusJson();
                if (st.contains("\"runtime_missing\"")) break;
                Thread.sleep(30L);
            }
            assert st.contains("\"runtime_missing\"") : "expected runtime_missing state, got " + st;
            assert st.contains("\"allInferredEos\":false") : "runtime_missing must never report allInferredEos=true";
        } finally {
            NativeAsrPipeline.stopSession();
            NativeAsrPipeline.setTestFactories(null, null);
        }
    }

    private static void testCrossModelRaceAndRecognizerInitFailureAndAtomicSnapshot() throws Exception {
        // 1. P1-04 regression: cross-model createEngine race — SenseVoice handle created for session A MUST be discarded
        // and NEVER recognize utterances belonging to Moonshine session B!
        final CountDownLatch senseVoiceEntered = new CountDownLatch(1);
        final CountDownLatch allowSenseVoiceReturn = new CountDownLatch(1);
        final AtomicBoolean senseVoiceDestroyed = new AtomicBoolean(false);
        final AtomicBoolean wrongModelUsed = new AtomicBoolean(false);
        final AtomicLong nextHandle = new AtomicLong(10L);

        NativeAsrAudioDecoder.DecoderFactory speechDecoder = () -> new NativeAsrAudioDecoder.SourceDecoder() {
            private boolean sent;
            @Override public void open(Context c, String u, Map<String, String> h) { sent = false; }
            @Override public void seekToMs(long p) { sent = false; }
            @Override public int decodeWindowChunk(short[] dst, int max, long t, long[] bounds, NativeAsrAudioDecoder.CancelProbe p) {
                if (sent) return -1;
                sent = true;
                int speech = 16000;
                int sil = 16000;
                for (int i = 0; i < speech; i++) dst[i] = (short) (Math.sin(2.0 * Math.PI * 440.0 * i / 16000.0) * 9000);
                for (int i = speech; i < speech + sil; i++) dst[i] = 0;
                bounds[0] = 0L;
                bounds[1] = 2000L;
                return speech + sil;
            }
            @Override public void close() {}
        };

        NativeAsrJni.Backend raceBackend = new NativeAsrJni.Backend() {
            @Override
            public long createEngine(int k, String d, String l, int t) {
                if (k == NativeAsrJni.ENGINE_SENSEVOICE) {
                    senseVoiceEntered.countDown();
                    try { allowSenseVoiceReturn.await(3, TimeUnit.SECONDS); } catch (InterruptedException ignored) {}
                    return 100L;
                }
                return nextHandle.incrementAndGet();
            }

            @Override
            public void destroyEngine(long h) {
                if (h == 100L) senseVoiceDestroyed.set(true);
            }

            @Override public void cancelGeneration(long h, int g) {}
            @Override public long[] segmentPcm16(long h, short[] p, int n, long s, boolean f) { return new long[0]; }

            @Override
            public NativeAsrJni.RecognitionOutcome recognizeUtterance(long h, short[] p, int n, int g) {
                if (h == 100L) {
                    wrongModelUsed.set(true);
                    return NativeAsrJni.RecognitionOutcome.success("zh", "WRONG_MODEL");
                }
                return NativeAsrJni.RecognitionOutcome.success("en", "MOONSHINE_OK");
            }

            @Override public String getBackendStatus(long h) { return "mock_ready"; }
            @Override public boolean isRuntimeAvailable() { return true; }
            @Override public boolean isEngineReady(long h) { return h != 0L; }
        };

        NativeAsrPipeline.setTestFactories(speechDecoder, raceBackend);
        try {
            int genA = NativeAsrPipeline.startSession(
                null, "file:///mock/a.mp4", "{}", NativeAsrJni.ENGINE_SENSEVOICE,
                "/mock/sv", "auto", 0L, 2000L, 10_000, 2);
            assert senseVoiceEntered.await(3, TimeUnit.SECONDS) : "SenseVoice createEngine did not start";

            int genB = NativeAsrPipeline.startSession(
                null, "file:///mock/b.mp4", "{}", NativeAsrJni.ENGINE_MOONSHINE,
                "/mock/moon", "en", 0L, 2000L, 10_000, 2);
            assert genB > genA;
            allowSenseVoiceReturn.countDown();

            // P1-05 regression: pollSnapshotJson atomically delivers final cue WITH allInferredEos=true!
            long deadline = System.currentTimeMillis() + 3000L;
            String snap = "";
            boolean sawCue = false;
            boolean sawEos = false;
            while (System.currentTimeMillis() < deadline) {
                snap = NativeAsrPipeline.pollSnapshotJson(genB);
                if (snap.contains("MOONSHINE_OK")) sawCue = true;
                if (snap.contains("\"allInferredEos\":true")) {
                    sawEos = true;
                    assert sawCue : "EOS reported before final cue was atomically delivered: " + snap;
                    break;
                }
                Thread.sleep(20L);
            }
            assert sawEos && sawCue : "expected atomic Moonshine cue + EOS, got " + snap;
            assert senseVoiceDestroyed.get() : "stale SenseVoice handle was not destroyed";
            assert !wrongModelUsed.get() : "stale SenseVoice handle recognized Moonshine session!";
        } finally {
            NativeAsrPipeline.stopSession();
            NativeAsrPipeline.setTestFactories(null, null);
        }

        // 2. New P1 regression: runtime available (dlopen OK) but recognizer init failed MUST enter model_init_failed
        // and NEVER mark allInferredEos=true!
        final AtomicBoolean brokenDestroyed = new AtomicBoolean(false);
        NativeAsrJni.Backend initFailedBackend = new NativeAsrJni.Backend() {
            @Override public long createEngine(int k, String d, String l, int t) { return 777L; }
            @Override public void destroyEngine(long h) { if (h == 777L) brokenDestroyed.set(true); }
            @Override public void cancelGeneration(long h, int g) {}
            @Override public long[] segmentPcm16(long h, short[] p, int n, long s, boolean f) { return new long[0]; }
            @Override public NativeAsrJni.RecognitionOutcome recognizeUtterance(long h, short[] p, int n, int g) {
                return NativeAsrJni.RecognitionOutcome.failure("model_files_missing");
            }
            @Override public String getBackendStatus(long h) { return "sherpa_recognizer_init_failed"; }
            @Override public boolean isRuntimeAvailable() { return true; }
            @Override public boolean isEngineReady(long h) { return false; }
        };

        NativeAsrPipeline.setTestFactories(speechDecoder, initFailedBackend);
        try {
            int gen = NativeAsrPipeline.startSession(
                null, "file:///mock/fail.mp4", "{}", NativeAsrJni.ENGINE_SENSEVOICE,
                "/mock/corrupt", "auto", 0L, 2000L, 10_000, 2);
            long deadline = System.currentTimeMillis() + 3000L;
            String snap = "";
            while (System.currentTimeMillis() < deadline) {
                snap = NativeAsrPipeline.pollSnapshotJson(gen);
                if (snap.contains("\"model_init_failed\"")) break;
                Thread.sleep(20L);
            }
            assert snap.contains("\"model_init_failed\"") : "expected model_init_failed, got " + snap;
            assert snap.contains("\"allInferredEos\":false") : "model_init_failed must never report allInferredEos=true";
            assert brokenDestroyed.get() : "failed engine handle should be destroyed";
        } finally {
            NativeAsrPipeline.stopSession();
            NativeAsrPipeline.setTestFactories(null, null);
        }
    }

    private static void testCrossOriginRedirectStripsSensitiveHeaders() throws Exception {
        // P1-13 regression: cross-origin 302 redirect strips BOTH Authorization AND non-safe custom X-Session-Token
        // while keeping safe media headers like User-Agent (full parity with ExternalLaunchParser / PlayerAPI).
        final AtomicBoolean targetSawAuth = new AtomicBoolean(false);
        final AtomicBoolean targetSawCustom = new AtomicBoolean(false);
        HttpServer targetSrv = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
        targetSrv.createContext("/media.mp4", ex -> {
            if (ex.getRequestHeaders().getFirst("Authorization") != null) {
                targetSawAuth.set(true);
            }
            if (ex.getRequestHeaders().getFirst("X-Session-Token") != null) {
                targetSawCustom.set(true);
            }
            ex.sendResponseHeaders(200, -1);
            ex.close();
        });
        targetSrv.start();
        int targetPort = targetSrv.getAddress().getPort();

        HttpServer originSrv = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
        originSrv.createContext("/redirect", ex -> {
            ex.getResponseHeaders().add("Location", "http://127.0.0.1:" + targetPort + "/media.mp4");
            ex.sendResponseHeaders(302, -1);
            ex.close();
        });
        originSrv.start();
        int originPort = originSrv.getAddress().getPort();

        try {
            Map<String, String> raw = new LinkedHashMap<>();
            raw.put("Authorization", "Bearer SECRET_TOKEN");
            raw.put("X-Session-Token", "CUSTOM_SECRET_SESSION");
            raw.put("User-Agent", "ABPlayer-Test");

            // Notice strictOriginHeaders=false, yet sensitive Authorization header MUST auto-enable strict origin isolation!
            NativeAsrAudioDecoder.ResolvedHttpTarget resolved =
                NativeAsrAudioDecoder.resolveHttpRedirectsWithScopedHeaders(
                    "http://127.0.0.1:" + originPort + "/redirect",
                    "http://127.0.0.1:" + originPort,
                    false,
                    raw);
            assert resolved.redirectsFollowed == 1 : "expected 1 redirect hop, got " + resolved.redirectsFollowed;
            assert resolved.url.endsWith("/media.mp4") : "expected resolved media URL, got " + resolved.url;
            assert !resolved.headers.containsKey("Authorization") : "Authorization leaked across redirect!";
            assert !resolved.headers.containsKey("X-Session-Token") : "Custom X-Session-Token leaked across strict redirect!";
            assert "ABPlayer-Test".equals(resolved.headers.get("User-Agent")) : "non-sensitive header lost";
            assert !targetSawAuth.get() : "target server received Authorization header on cross-origin redirect!";
            assert !targetSawCustom.get() : "target server received custom X-Session-Token on cross-origin redirect!";

            // P1-C fail-closed regression 1: redirect to unreachable target (exception path) MUST NOT re-authorize target!
            HttpServer deadTarget = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
            int deadPort = deadTarget.getAddress().getPort();
            deadTarget.stop(0);
            originSrv.createContext("/redirect-dead", ex -> {
                ex.getResponseHeaders().add("Location", "http://127.0.0.1:" + deadPort + "/unreachable.mp4");
                ex.sendResponseHeaders(302, -1);
                ex.close();
            });
            NativeAsrAudioDecoder.ResolvedHttpTarget deadRes =
                NativeAsrAudioDecoder.resolveHttpRedirectsWithScopedHeaders(
                    "http://127.0.0.1:" + originPort + "/redirect-dead",
                    "http://127.0.0.1:" + originPort,
                    false,
                    raw);
            assert !deadRes.headers.containsKey("Authorization") : "fail-closed exception branch leaked Authorization!";
            assert !deadRes.headers.containsKey("X-Session-Token") : "fail-closed exception branch leaked X-Session-Token!";
            assert "ABPlayer-Test".equals(deadRes.headers.get("User-Agent")) : "safe User-Agent lost on exception branch";

            // P1-C fail-closed regression 2: >5-hop redirect loop MUST fail-closed to safe headers only!
            originSrv.createContext("/loop", ex -> {
                ex.getResponseHeaders().add("Location", "http://127.0.0.1:" + originPort + "/loop");
                ex.sendResponseHeaders(302, -1);
                ex.close();
            });
            NativeAsrAudioDecoder.ResolvedHttpTarget loopRes =
                NativeAsrAudioDecoder.resolveHttpRedirectsWithScopedHeaders(
                    "http://127.0.0.1:" + originPort + "/loop",
                    "http://127.0.0.1:" + originPort,
                    false,
                    raw);
            assert loopRes.redirectsFollowed == 5 : "expected 5 redirect hops cap";
            assert !loopRes.headers.containsKey("Authorization") : "max-hop fail-closed branch leaked Authorization!";
            assert !loopRes.headers.containsKey("X-Session-Token") : "max-hop fail-closed branch leaked X-Session-Token!";
            assert "ABPlayer-Test".equals(loopRes.headers.get("User-Agent")) : "safe User-Agent lost on max-hop branch";
        } finally {
            originSrv.stop(0);
            targetSrv.stop(0);
        }
    }

    private static void testParseNativeOutcomeWithSenseVoiceAngleBracketTags() {
        NativeAsrJni.RecognitionOutcome en = NativeAsrJni.parseNativeOutcome("OK|<|en|>|Welcome to AB Player.");
        assert en.ok : "expected ok for SenseVoice en tag";
        assert "en".equals(en.language) : "expected lang=en, got: " + en.language;
        assert "Welcome to AB Player.".equals(en.text) : "unexpected text: " + en.text;

        NativeAsrJni.RecognitionOutcome zh = NativeAsrJni.parseNativeOutcome("OK|<|zh|>|确认旧字幕立即清空。");
        assert zh.ok && "zh".equals(zh.language) && "确认旧字幕立即清空。".equals(zh.text)
            : "unexpected zh parse: lang=" + zh.language + " text=" + zh.text;

        NativeAsrJni.RecognitionOutcome chained = NativeAsrJni.parseNativeOutcome("OK|<|en|><|NEUTRAL|>|Hello");
        assert chained.ok && "en".equals(chained.language) && "Hello".equals(chained.text)
            : "unexpected chained parse: lang=" + chained.language + " text=" + chained.text;

        NativeAsrJni.RecognitionOutcome clean = NativeAsrJni.parseNativeOutcome("OK|ja|こんにちは");
        assert clean.ok && "ja".equals(clean.language) && "こんにちは".equals(clean.text)
            : "unexpected clean parse: lang=" + clean.language + " text=" + clean.text;
    }

    static void testScopedHttpMediaDataSourceStripsAuthOnDynamicGetRedirect() throws Exception {
        byte[] payload = new byte[128 * 1024];
        for (int i = 0; i < payload.length; i++) payload[i] = (byte) ((i * 31 + 7) & 0xFF);
        AtomicBoolean cdnSawAuth = new AtomicBoolean(false);
        AtomicBoolean cdnSawCookie = new AtomicBoolean(false);
        AtomicBoolean cdnSawEmby = new AtomicBoolean(false);
        AtomicBoolean originSawAuth = new AtomicBoolean(false);

        HttpServer cdnServer = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
        int cdnPort = cdnServer.getAddress().getPort();
        cdnServer.createContext("/audio.m4a", ex -> {
            if (ex.getRequestHeaders().containsKey("Authorization")) cdnSawAuth.set(true);
            if (ex.getRequestHeaders().containsKey("Cookie")) cdnSawCookie.set(true);
            if (ex.getRequestHeaders().containsKey("X-Emby-Token")) cdnSawEmby.set(true);
            String range = ex.getRequestHeaders().getFirst("Range");
            int start = 0;
            int end = payload.length - 1;
            if (range != null && range.startsWith("bytes=")) {
                String[] parts = range.substring(6).split("-", -1);
                start = Integer.parseInt(parts[0]);
                if (parts.length > 1 && !parts[1].isEmpty()) {
                    end = Math.min(payload.length - 1, Integer.parseInt(parts[1]));
                }
            }
            int len = Math.max(0, end - start + 1);
            ex.getResponseHeaders().add("Content-Range", "bytes " + start + "-" + end + "/" + payload.length);
            ex.sendResponseHeaders(206, len);
            ex.getResponseBody().write(payload, start, len);
            ex.close();
        });
        cdnServer.start();

        HttpServer originServer = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
        int originPort = originServer.getAddress().getPort();
        originServer.createContext("/stream", ex -> {
            if ("HEAD".equalsIgnoreCase(ex.getRequestMethod())) {
                // HEAD succeeds directly on origin without redirect (simulating dynamic GET/Range redirect!).
                ex.sendResponseHeaders(200, -1);
                ex.close();
                return;
            }
            if (ex.getRequestHeaders().containsKey("Authorization")) originSawAuth.set(true);
            ex.getResponseHeaders().add("Location", "http://127.0.0.1:" + cdnPort + "/audio.m4a");
            ex.sendResponseHeaders(302, -1);
            ex.close();
        });
        originServer.start();

        try {
            Map<String, String> headers = new LinkedHashMap<>();
            headers.put("Authorization", "Bearer top-secret");
            headers.put("Cookie", "sid=secret");
            headers.put("X-Emby-Token", "emby-secret");
            headers.put("User-Agent", "ABPlayer-Test");

            NativeAsrAudioDecoder.ScopedHttpRangeReader ds =
                new NativeAsrAudioDecoder.ScopedHttpRangeReader(
                    "http://127.0.0.1:" + originPort + "/stream",
                    "http://127.0.0.1:" + originPort,
                    true,
                    headers);
            try {
                assert ds.getSize() == payload.length : "unexpected getSize: " + ds.getSize();
                byte[] buf = new byte[4096];
                int n1 = ds.readAt(0, buf, 0, buf.length);
                assert n1 == buf.length : "short read1: " + n1;
                for (int i = 0; i < buf.length; i++) {
                    assert buf[i] == payload[i] : "payload mismatch at " + i;
                }
                int n2 = ds.readAt(90_000, buf, 0, buf.length);
                assert n2 == buf.length : "short read2: " + n2;
                for (int i = 0; i < buf.length; i++) {
                    assert buf[i] == payload[90_000 + i] : "payload mismatch at offset " + (90_000 + i);
                }
                assert originSawAuth.get() : "origin should have received Authorization on same-origin hop";
                assert !cdnSawAuth.get() : "Authorization leaked on dynamic GET/Range cross-origin redirect!";
                assert !cdnSawCookie.get() : "Cookie leaked on dynamic GET/Range cross-origin redirect!";
                assert !cdnSawEmby.get() : "X-Emby-Token leaked on dynamic GET/Range cross-origin redirect!";
            } finally {
                ds.close();
            }
        } finally {
            originServer.stop(0);
            cdnServer.stop(0);
        }
    }

    static void testScopedHttpRangeReaderNonRange200NoAmplification() throws Exception {
        byte[] payload = new byte[1024 * 1024]; // 1 MiB
        for (int i = 0; i < payload.length; i++) payload[i] = (byte) ((i * 17 + 3) & 0xFF);
        AtomicInteger getCount = new AtomicInteger(0);
        AtomicLong bytesWritten = new AtomicLong(0L);

        HttpServer server = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
        int port = server.getAddress().getPort();
        server.createContext("/noranges.mp3", ex -> {
            getCount.incrementAndGet();
            ex.sendResponseHeaders(200, payload.length);
            try {
                ex.getResponseBody().write(payload);
                bytesWritten.addAndGet(payload.length);
            } catch (Exception ignored) {}
            ex.close();
        });
        server.start();

        try {
            Map<String, String> headers = new LinkedHashMap<>();
            headers.put("Authorization", "Bearer test-token");
            NativeAsrAudioDecoder.ScopedHttpRangeReader ds = new NativeAsrAudioDecoder.ScopedHttpRangeReader(
                "http://127.0.0.1:" + port + "/noranges.mp3",
                "http://127.0.0.1:" + port,
                true,
                headers);
            try {
                byte[] chunk = new byte[32768];
                int pos = 0;
                while (pos < payload.length) {
                    int n = ds.readAt(pos, chunk, 0, Math.min(chunk.length, payload.length - pos));
                    assert n > 0 : "unexpected EOF at " + pos;
                    for (int i = 0; i < n; i++) {
                        assert chunk[i] == payload[pos + i] : "non-range data mismatch at " + (pos + i);
                    }
                    pos += n;
                }
                assert getCount.get() == 1 : "expected single sequential GET on HTTP 200 server, got " + getCount.get();
                assert bytesWritten.get() == payload.length : "unexpected read amplification: " + bytesWritten.get();

                // Large backward/random seek (>256 KiB) on non-Range server must fail fast rather than re-downloading.
                boolean threw = false;
                try {
                    ds.readAt(512 * 1024, chunk, 0, 1024);
                } catch (NativeAsrAudioDecoder.UnsupportedSourceException expected) {
                    threw = true;
                }
                assert threw : "expected UnsupportedSourceException on large seek for non-Range HTTP 200 server";
            } finally {
                ds.close();
            }
        } finally {
            server.stop(0);
        }
    }

    static void testInferenceErrorDoesNotAdvanceCoveragePastGap() throws Exception {
        AtomicInteger callSeq = new AtomicInteger(0);
        NativeAsrJni.Backend flaky = new NativeAsrJni.Backend() {
            @Override public long createEngine(int engineKind, String modelDir, String languageHint, int numThreads) { return 777L; }
            @Override public void destroyEngine(long handle) {}
            @Override public void cancelGeneration(long handle, int generationFence) {}
            @Override public long[] segmentPcm16(long handle, short[] pcm16, int sampleCount, long streamStartMs, boolean flushEos) {
                return NativeAsrJni.segmentPcm16Java(pcm16, sampleCount, streamStartMs, flushEos);
            }
            @Override public NativeAsrJni.RecognitionOutcome recognizeUtterance(
                    long handle, short[] pcm16, int sampleCount, int generation) {
                int idx = callSeq.incrementAndGet();
                if (idx == 1) return NativeAsrJni.RecognitionOutcome.success("en", "first ok");
                if (idx == 2) return new NativeAsrJni.RecognitionOutcome(false, false, false, "", "", "transient_ort_err");
                if (idx == 3) return NativeAsrJni.RecognitionOutcome.success("en", "third ok");
                return NativeAsrJni.RecognitionOutcome.success("en", "retry ok " + idx);
            }
            @Override public String getBackendStatus(long handle) { return "mock_cpu"; }
            @Override public boolean isRuntimeAvailable() { return true; }
        };

        // 3 clear 1s speech bursts separated by 1s silence (total 7s).
        final short[] audio = new short[SR * 7];
        for (int burst = 0; burst < 3; burst++) {
            int start = (burst * 2) * SR + 2000;
            for (int i = 0; i < 12000; i++) {
                audio[start + i] = (short) (Math.sin(i * 0.1) * 14000.0);
            }
        }
        NativeAsrAudioDecoder.DecoderFactory factory = () -> new NativeAsrAudioDecoder.SourceDecoder() {
            private int cursor = 0;
            @Override public void open(Context context, String sourceUrl, Map<String, String> headers) {}
            @Override public void seekToMs(long positionMs) { cursor = (int) Math.min(audio.length, Math.max(0L, (positionMs * SR) / 1000L)); }
            @Override public int decodeWindowChunk(short[] dst16kMono, int maxSamples, long targetEndMs,
                                                   long[] outTimeBoundsMs, NativeAsrAudioDecoder.CancelProbe cancelProbe) {
                if (cancelProbe != null && cancelProbe.isCancelled()) return 0;
                if (cursor >= audio.length) return -1;
                int n = Math.min(Math.min(maxSamples, SR), audio.length - cursor);
                System.arraycopy(audio, cursor, dst16kMono, 0, n);
                outTimeBoundsMs[0] = (cursor * 1000L) / SR;
                cursor += n;
                outTimeBoundsMs[1] = (cursor * 1000L) / SR;
                return n;
            }
            @Override public void close() {}
        };
        NativeAsrPipeline.setTestFactories(factory, flaky);
        try {
            int gen = NativeAsrPipeline.startSession(null, "file:///flaky.mp4", "{}", 0, "/tmp/m", "en", 0L, 7000L, 12000, 1);
            assert gen > 0 : "startSession failed";
            long deadline = System.currentTimeMillis() + 5000L;
            String lastSnap = "";
            boolean sawThird = false;
            while (System.currentTimeMillis() < deadline) {
                lastSnap = NativeAsrPipeline.pollSnapshotJson(gen);
                if (lastSnap.contains("third ok")) sawThird = true;
                if (sawThird && callSeq.get() >= 3) break;
                Thread.sleep(30);
            }
            assert sawThird : "expected third utterance cue to still emit live; snap=" + lastSnap;
            String status = NativeAsrPipeline.getStatusJson();
            long inferredMs = extractJsonLong(status, "inferredUpToMs");
            assert inferredMs > 0L && inferredMs < 3500L :
                "inferredUpToMs must stop before failed 2nd utterance gap! got=" + inferredMs + " status=" + status;
            assert !status.contains("\"allInferredEos\":true") : "allInferredEos must remain false after inference failure";

            // Seek back to 0 and let all 3 utterances succeed cleanly: EOS & full 7000ms coverage MUST recover!
            NativeAsrPipeline.notifySeek(gen, 0L);
            long retryDeadline = System.currentTimeMillis() + 5000L;
            String retryStatus = "";
            while (System.currentTimeMillis() < retryDeadline) {
                retryStatus = NativeAsrPipeline.getStatusJson();
                if (retryStatus.contains("\"allInferredEos\":true")) break;
                Thread.sleep(30);
            }
            assert retryStatus.contains("\"allInferredEos\":true") :
                "expected allInferredEos=true after clean seek-retry, got " + retryStatus;
            assert extractJsonLong(retryStatus, "inferredUpToMs") == 7000L :
                "expected inferredUpToMs=7000 after clean seek-retry, got " + retryStatus;
        } finally {
            NativeAsrPipeline.stopSession();
            NativeAsrPipeline.setTestFactories(null, null);
        }
    }

    private static long extractJsonLong(String json, String key) {
        String needle = "\"" + key + "\":";
        int idx = json.indexOf(needle);
        if (idx < 0) return -1L;
        int p = idx + needle.length();
        int end = p;
        while (end < json.length() && (Character.isDigit(json.charAt(end)) || json.charAt(end) == '-')) end++;
        return Long.parseLong(json.substring(p, end));
    }

    public static void main(String[] args) throws Exception {
        testParseNativeOutcomeWithSenseVoiceAngleBracketTags();
        testResampleWithOverflowAndHeaderOriginFilter();
        testStreamingVadContinuous13sChunked();
        testLookaheadEosPauseSeekAndRapidSourceSwitch();
        testRuntimeMissingFailsFastWithoutFakeEos();
        testCrossModelRaceAndRecognizerInitFailureAndAtomicSnapshot();
        testCrossOriginRedirectStripsSensitiveHeaders();
        testScopedHttpMediaDataSourceStripsAuthOnDynamicGetRedirect();
        testScopedHttpRangeReaderNonRange200NoAmplification();
        testInferenceErrorDoesNotAdvanceCoveragePastGap();
        System.out.println("NativeAsrPipelineTest: ALL PASSED");
    }
}
