package com.abplayer.xr;

import android.content.Context;
import android.os.Build;
import android.os.PowerManager;
import android.os.Process;
import android.util.Log;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.ConcurrentLinkedQueue;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.locks.Condition;
import java.util.concurrent.locks.ReentrantLock;

/**
 * Independent two-thread lookahead audio decode &amp; on-device offline ASR pipeline for PICO Space Pro.
 *
 * Architecture &amp; Guardrails:
 *  - Completely decoupled from ExoPlayer, VideoOutput.java, and SpatialDsp.java.
 *  - Runs on exactly 2 low-priority background daemon threads:
 *      1. ABPlayer-AsrDecode: MediaExtractor/MediaCodec lookahead 8-15s ahead of playback + stateful streaming VAD.
 *      2. ABPlayer-AsrInfer: On-device SenseVoice/Moonshine inference via sherpa-onnx C API capped to 2 CPU threads (max 3).
 *  - Stateful streaming VAD preserves active utterance PCM across arbitrary decode chunk boundaries (zero dropped continuous speech).
 *  - Bounded memory: 4-slot utterance queue (each <= 10s @ 16kHz PCM16 = 320KB; total queue <= 1.28MB)
 *    and 64-entry output cue ring.
 *  - Synchronized handle lifecycle + atomic (sessionGeneration, seekEpoch) fences eliminate UAF and source-switch deadlocks.
 *  - Confirmed inference watermark (inferredUpToMs + allInferredEos) separated strictly from decodedUpToMs.
 */
public final class NativeAsrPipeline {
    private static final String TAG = "ABPlayerAsr";

    public static final int MIN_LOOKAHEAD_MS = 8_000;
    public static final int MAX_LOOKAHEAD_MS = 15_000;
    public static final int DEFAULT_LOOKAHEAD_MS = 12_000;
    private static final int BACKFILL_MS = 1_500;
    private static final int WAKE_MARGIN_MS = 500;
    private static final int MAX_QUEUED_UTTERANCES = 4;
    private static final int MAX_OUTPUT_CUES = 64;
    private static final int CHUNK_WINDOW_SAMPLES = NativeAsrAudioDecoder.TARGET_SAMPLE_RATE * 4; // 4s chunk (128 KB)
    private static final int MAX_UTTERANCE_SAMPLES = NativeAsrAudioDecoder.TARGET_SAMPLE_RATE * 10; // 10s hard cap (320 KB)

    private static final class SessionConfig {
        final int generation;
        final Context appContext;
        final String sourceUrl;
        final Map<String, String> headers;
        final String headerScopeOrigin;
        final boolean strictOriginHeaders;
        final int engineKind;
        final String modelDir;
        final String languageHint;
        final long initialPlaybackMs;
        final long durationMs;
        final int lookaheadMs;
        final int numThreads;

        SessionConfig(int generation, Context appContext, String sourceUrl, Map<String, String> headers,
                      String headerScopeOrigin, boolean strictOriginHeaders,
                      int engineKind, String modelDir, String languageHint, long initialPlaybackMs,
                      long durationMs, int lookaheadMs, int numThreads) {
            this.generation = generation;
            this.appContext = appContext;
            this.sourceUrl = sourceUrl;
            this.headers = headers;
            this.headerScopeOrigin = headerScopeOrigin != null ? headerScopeOrigin : "";
            this.strictOriginHeaders = strictOriginHeaders;
            this.engineKind = engineKind;
            this.modelDir = modelDir;
            this.languageHint = languageHint;
            this.initialPlaybackMs = Math.max(0L, initialPlaybackMs);
            this.durationMs = Math.max(0L, durationMs);
            this.lookaheadMs = clampLookahead(lookaheadMs);
            this.numThreads = Math.max(1, Math.min(3, numThreads));
        }
    }

    private static final class UtteranceTask {
        final int generation;
        final int seekEpoch;
        final long startMs;
        final long endMs;
        final short[] pcm16;

        UtteranceTask(int generation, int seekEpoch, long startMs, long endMs, short[] pcm16) {
            this.generation = generation;
            this.seekEpoch = seekEpoch;
            this.startMs = startMs;
            this.endMs = endMs;
            this.pcm16 = pcm16;
        }
    }

    private static final class CueResult {
        final int generation;
        final int seekEpoch;
        final long startMs;
        final long endMs;
        final String language;
        final String text;

        CueResult(int generation, int seekEpoch, long startMs, long endMs, String language, String text) {
            this.generation = generation;
            this.seekEpoch = seekEpoch;
            this.startMs = startMs;
            this.endMs = endMs;
            this.language = language != null ? language : "";
            this.text = text != null ? text : "";
        }
    }

    /**
     * Stateful streaming adaptive-energy VAD matching NativeAsrEngine.cpp (AbpAsrStreamingVad).
     * Retains noise floor, 180ms pre-roll, and active utterance PCM across arbitrary decode chunk sizes
     * so continuous monologues (>6s) never lose speech at chunk boundaries.
     */
    static final class StreamingVad {
        private static final int SR = NativeAsrAudioDecoder.TARGET_SAMPLE_RATE;
        private static final int FRAME_SAMPLES = 320;      // 20 ms
        private static final int FRAME_MS = 20;
        private static final float MIN_RMS = 0.014f;
        private static final float FLOOR_MULT = 2.6f;
        private static final float EMA_ALPHA = 0.05f;
        private static final int ONSET_FRAMES = 5;         // 100 ms
        private static final int MIN_SPEECH_FRAMES = 15;   // 300 ms
        private static final int END_SILENCE_FRAMES = 21;  // 420 ms
        private static final int MAX_UTT_FRAMES = 500;     // 10,000 ms hard cap
        private static final int PRE_ROLL_FRAMES = 9;      // 180 ms
        private static final int POST_ROLL_FRAMES = 6;     // 120 ms

        interface Sink {
            void onUtterance(long startMs, long endMs, short[] pcm16);
        }

        private float noiseFloor;
        private boolean inSpeech;
        private int onsetRun;
        private int silenceRun;
        private int speechActiveFrames;
        private int lastSpeechFrameInUtt;
        private long uttStartMs;
        private long onsetStartMs;

        private final short[] residual = new short[FRAME_SAMPLES];
        private int residualCount;
        private long residualStartMs;

        private final short[] preRollPcm = new short[PRE_ROLL_FRAMES * FRAME_SAMPLES];
        private int preRollFrames;

        private final short[] onsetPcm = new short[ONSET_FRAMES * FRAME_SAMPLES];
        private final float[] onsetRms = new float[ONSET_FRAMES];

        private final short[] activePcm = new short[(MAX_UTT_FRAMES + END_SILENCE_FRAMES) * FRAME_SAMPLES];
        private final float[] activeRms = new float[MAX_UTT_FRAMES + END_SILENCE_FRAMES];
        private int activeFrameCount;

        StreamingVad() {
            reset();
        }

        boolean isInSpeech() {
            return inSpeech || onsetRun > 0;
        }

        void reset() {
            noiseFloor = MIN_RMS * 0.35f;
            inSpeech = false;
            onsetRun = 0;
            silenceRun = 0;
            speechActiveFrames = 0;
            lastSpeechFrameInUtt = 0;
            uttStartMs = 0L;
            onsetStartMs = 0L;
            residualCount = 0;
            residualStartMs = 0L;
            preRollFrames = 0;
            activeFrameCount = 0;
        }

        void push(short[] pcm, int sampleCount, long chunkStartMs, boolean flushEos, Sink sink) {
            long safeStart = Math.max(0L, chunkStartMs);
            if (pcm != null && sampleCount > 0) {
                int offset = 0;
                if (residualCount > 0) {
                    int need = FRAME_SAMPLES - residualCount;
                    int take = Math.min(need, sampleCount);
                    System.arraycopy(pcm, 0, residual, residualCount, take);
                    residualCount += take;
                    offset += take;
                    if (residualCount == FRAME_SAMPLES) {
                        processFrame(residual, 0, residualStartMs, sink);
                        residualCount = 0;
                    }
                }
                while (offset + FRAME_SAMPLES <= sampleCount) {
                    long frameMs = safeStart + ((offset * 1000L) / SR);
                    processFrame(pcm, offset, frameMs, sink);
                    offset += FRAME_SAMPLES;
                }
                if (offset < sampleCount) {
                    int rem = sampleCount - offset;
                    System.arraycopy(pcm, offset, residual, 0, rem);
                    residualCount = rem;
                    residualStartMs = safeStart + ((offset * 1000L) / SR);
                }
            }
            if (flushEos) {
                flush(sink);
            }
        }

        void flush(Sink sink) {
            if (inSpeech && speechActiveFrames >= MIN_SPEECH_FRAMES && activeFrameCount > 0) {
                int emitFrames = Math.min(activeFrameCount, lastSpeechFrameInUtt + 1 + POST_ROLL_FRAMES);
                emitUtterance(emitFrames, sink);
            }
            reset();
        }

        private void pushPreRoll(short[] src, int off) {
            if (preRollFrames >= PRE_ROLL_FRAMES) {
                System.arraycopy(preRollPcm, FRAME_SAMPLES, preRollPcm, 0, (PRE_ROLL_FRAMES - 1) * FRAME_SAMPLES);
                preRollFrames = PRE_ROLL_FRAMES - 1;
            }
            System.arraycopy(src, off, preRollPcm, preRollFrames * FRAME_SAMPLES, FRAME_SAMPLES);
            preRollFrames++;
        }

        private void emitUtterance(int emitFrames, Sink sink) {
            if (emitFrames <= 0 || sink == null) return;
            int clampedFrames = Math.min(emitFrames, activeFrameCount);
            int samples = Math.min(clampedFrames * FRAME_SAMPLES, MAX_UTTERANCE_SAMPLES);
            if (samples < FRAME_SAMPLES) return;
            long endMs = uttStartMs + ((samples * 1000L) / SR);
            short[] copy = Arrays.copyOf(activePcm, samples);
            sink.onUtterance(uttStartMs, endMs, copy);
        }

        private void processFrame(short[] src, int off, long frameMs, Sink sink) {
            double sumSq = 0.0;
            for (int i = 0; i < FRAME_SAMPLES; i++) {
                float v = src[off + i] / 32768.0f;
                sumSq += v * v;
            }
            float rms = (float) Math.sqrt(sumSq / FRAME_SAMPLES);
            float thresh = Math.max(MIN_RMS, noiseFloor * FLOOR_MULT);
            boolean voice = rms >= thresh;

            if (!inSpeech) {
                if (voice) {
                    if (onsetRun == 0) onsetStartMs = frameMs;
                    System.arraycopy(src, off, onsetPcm, onsetRun * FRAME_SAMPLES, FRAME_SAMPLES);
                    onsetRms[onsetRun] = rms;
                    onsetRun++;
                    if (onsetRun >= ONSET_FRAMES) {
                        inSpeech = true;
                        activeFrameCount = 0;
                        long preMs = (long) preRollFrames * FRAME_MS;
                        uttStartMs = Math.max(0L, onsetStartMs - preMs);
                        if (preRollFrames > 0) {
                            System.arraycopy(preRollPcm, 0, activePcm, 0, preRollFrames * FRAME_SAMPLES);
                            for (int i = 0; i < preRollFrames; i++) activeRms[i] = noiseFloor;
                            activeFrameCount = preRollFrames;
                            preRollFrames = 0;
                        }
                        System.arraycopy(onsetPcm, 0, activePcm, activeFrameCount * FRAME_SAMPLES, onsetRun * FRAME_SAMPLES);
                        for (int i = 0; i < onsetRun; i++) activeRms[activeFrameCount + i] = onsetRms[i];
                        activeFrameCount += onsetRun;
                        speechActiveFrames = onsetRun;
                        lastSpeechFrameInUtt = activeFrameCount - 1;
                        silenceRun = 0;
                        onsetRun = 0;
                    }
                } else {
                    if (onsetRun > 0) {
                        for (int i = 0; i < onsetRun; i++) {
                            pushPreRoll(onsetPcm, i * FRAME_SAMPLES);
                        }
                        onsetRun = 0;
                    }
                    pushPreRoll(src, off);
                    noiseFloor = noiseFloor * (1f - EMA_ALPHA) + rms * EMA_ALPHA;
                }
                return;
            }

            if (activeFrameCount < activeRms.length) {
                System.arraycopy(src, off, activePcm, activeFrameCount * FRAME_SAMPLES, FRAME_SAMPLES);
                activeRms[activeFrameCount] = rms;
                activeFrameCount++;
            }
            if (voice) {
                speechActiveFrames++;
                lastSpeechFrameInUtt = activeFrameCount - 1;
                silenceRun = 0;
            } else {
                silenceRun++;
            }

            if (silenceRun >= END_SILENCE_FRAMES) {
                if (speechActiveFrames >= MIN_SPEECH_FRAMES) {
                    int emitFrames = Math.min(activeFrameCount, lastSpeechFrameInUtt + 1 + POST_ROLL_FRAMES);
                    emitUtterance(emitFrames, sink);
                }
                inSpeech = false;
                onsetRun = 0;
                silenceRun = 0;
                speechActiveFrames = 0;
                activeFrameCount = 0;
                return;
            }

            if (activeFrameCount >= MAX_UTT_FRAMES) {
                int searchFrom = Math.max(MIN_SPEECH_FRAMES, activeFrameCount - MAX_UTT_FRAMES / 4);
                int splitFrame = activeFrameCount - 1;
                float minE = Float.MAX_VALUE;
                for (int k = searchFrom; k < activeFrameCount; k++) {
                    if (activeRms[k] < minE) {
                        minE = activeRms[k];
                        splitFrame = k;
                    }
                }
                int emitFrames = splitFrame + 1;
                emitUtterance(emitFrames, sink);

                int remain = activeFrameCount - emitFrames;
                uttStartMs += (long) emitFrames * FRAME_MS;
                if (remain > 0) {
                    System.arraycopy(activePcm, emitFrames * FRAME_SAMPLES, activePcm, 0, remain * FRAME_SAMPLES);
                    System.arraycopy(activeRms, emitFrames, activeRms, 0, remain);
                    activeFrameCount = remain;
                    speechActiveFrames = remain;
                    lastSpeechFrameInUtt = remain - 1;
                    silenceRun = 0;
                } else {
                    inSpeech = false;
                    onsetRun = 0;
                    silenceRun = 0;
                    speechActiveFrames = 0;
                    activeFrameCount = 0;
                }
            }
        }
    }

    private static final NativeAsrPipeline INSTANCE = new NativeAsrPipeline();

    private final ReentrantLock stateLock = new ReentrantLock();
    private final Condition stateChanged = stateLock.newCondition();

    private final AtomicInteger sessionGen = new AtomicInteger(0);
    private final AtomicInteger seekEpoch = new AtomicInteger(0);
    private final ArrayBlockingQueue<UtteranceTask> utteranceQueue = new ArrayBlockingQueue<>(MAX_QUEUED_UTTERANCES);
    private final ConcurrentLinkedQueue<CueResult> outputQueue = new ConcurrentLinkedQueue<>();

    private volatile NativeAsrAudioDecoder.DecoderFactory decoderFactory = NativeAsrAudioDecoder::createDefaultDecoder;
    private volatile SessionConfig activeConfig;
    private volatile long playbackPositionMs = 0L;
    private volatile boolean playbackPlaying = true;
    private volatile long decodedUpToMs = -1L;
    private volatile long inferredSegmentStartMs = 0L;
    private volatile long inferredUpToMs = -1L;
    private volatile boolean decodeEos = false;
    private volatile boolean allInferredEos = false;
    private volatile boolean inferBusy = false;
    private volatile boolean hadInferenceError = false;
    private volatile boolean segmentHasInferenceGap = false;
    private volatile boolean seekPending = false;
    private volatile long seekTargetMs = 0L;
    private volatile boolean resumeNeedsSeek = false;
    private volatile String stateLabel = "idle";
    private volatile String backendStatus = "uninitialized";
    private volatile boolean runtimeAvailable = false;
    private volatile int engineReadyForGen = 0;
    private volatile String lastError = "";
    private volatile int inferredCount = 0;
    private volatile float lastInferenceMs = 0f;
    private volatile boolean thermalThrottled = false;
    private volatile long lastThermalCheckMs = 0L;
    private long nativeEngineHandle = 0L; // guarded strictly by stateLock
    private boolean workersStarted = false;

    private Thread decodeThread;
    private Thread inferThread;

    private NativeAsrPipeline() {}

    static void setTestFactories(NativeAsrAudioDecoder.DecoderFactory decFactory, NativeAsrJni.Backend backendOverride) {
        INSTANCE.decoderFactory = decFactory != null ? decFactory : NativeAsrAudioDecoder::createDefaultDecoder;
        NativeAsrJni.setTestBackendOverride(backendOverride);
    }

    public static int startSession(
            Context context,
            String sourceUrl,
            String headersJson,
            int engineKind,
            String modelDir,
            String languageHint,
            long initialPlaybackMs,
            long durationMs,
            int lookaheadMs,
            int numThreads) {
        return startSessionScoped(context, sourceUrl, headersJson, "", false, engineKind, modelDir,
            languageHint, initialPlaybackMs, durationMs, lookaheadMs, numThreads);
    }

    public static int startSessionScoped(
            Context context,
            String sourceUrl,
            String headersJson,
            String headerScopeOrigin,
            boolean strictOriginHeaders,
            int engineKind,
            String modelDir,
            String languageHint,
            long initialPlaybackMs,
            long durationMs,
            int lookaheadMs,
            int numThreads) {
        return INSTANCE.startSessionInternal(context, sourceUrl, headersJson, headerScopeOrigin, strictOriginHeaders,
            engineKind, modelDir, languageHint, initialPlaybackMs, durationMs, lookaheadMs, numThreads);
    }

    public static void updatePlaybackClock(int generation, long playbackMs, boolean isPlaying) {
        INSTANCE.updatePlaybackClockInternal(generation, playbackMs, isPlaying);
    }

    public static int notifySeek(int generation, long newPlaybackMs) {
        return INSTANCE.notifySeekInternal(generation, newPlaybackMs);
    }

    public static int notifyPause(int generation) {
        return INSTANCE.notifyPauseInternal(generation);
    }

    public static void stopSession() {
        INSTANCE.stopSessionInternal();
    }

    public static String drainResultsJson(int generation) {
        return INSTANCE.drainResultsJsonInternal(generation);
    }

    public static String getStatusJson() {
        return INSTANCE.getStatusJsonInternal();
    }

    /**
     * Atomically drains cues for {@code generation} AND snapshots pipeline status under a single
     * {@code stateLock} acquisition so callers can never observe {@code allInferredEos=true}
     * without the final cue (P1-05).
     */
    public static String pollSnapshotJson(int generation) {
        return INSTANCE.pollSnapshotJsonInternal(generation);
    }

    static int clampLookahead(int ms) {
        return Math.max(MIN_LOOKAHEAD_MS, Math.min(MAX_LOOKAHEAD_MS, ms));
    }

    private void ensureWorkersStartedLocked() {
        if (workersStarted) return;
        workersStarted = true;
        decodeThread = new Thread(this::decodeLoop, "ABPlayer-AsrDecode");
        decodeThread.setPriority(Thread.MIN_PRIORITY + 1);
        decodeThread.setDaemon(true);
        decodeThread.start();

        inferThread = new Thread(this::inferLoop, "ABPlayer-AsrInfer");
        inferThread.setPriority(Thread.MIN_PRIORITY + 1);
        inferThread.setDaemon(true);
        inferThread.start();
    }

    private int startSessionInternal(
            Context context,
            String sourceUrl,
            String headersJson,
            String headerScopeOrigin,
            boolean strictOriginHeaders,
            int engineKind,
            String modelDir,
            String languageHint,
            long initialPlaybackMs,
            long durationMs,
            int lookaheadMs,
            int numThreads) {
        if (sourceUrl == null || sourceUrl.trim().isEmpty()) {
            lastError = "empty_source_url";
            stateLabel = "error";
            return 0;
        }
        String cleanUrl = sourceUrl.trim();
        Map<String, String> parsedHeaders = parseHeadersSafe(headersJson);
        Context appCtx = context != null ? context.getApplicationContext() : null;

        int gen;
        int epoch;
        stateLock.lock();
        try {
            ensureWorkersStartedLocked();
            gen = sessionGen.incrementAndGet();
            epoch = seekEpoch.incrementAndGet();
            utteranceQueue.clear();
            outputQueue.clear();
            playbackPositionMs = Math.max(0L, initialPlaybackMs);
            playbackPlaying = true;
            decodedUpToMs = -1L;
            inferredSegmentStartMs = Math.max(0L, playbackPositionMs - BACKFILL_MS);
            inferredUpToMs = -1L;
            decodeEos = false;
            allInferredEos = false;
            hadInferenceError = false;
            segmentHasInferenceGap = false;
            seekPending = false;
            resumeNeedsSeek = false;
            seekTargetMs = playbackPositionMs;
            lastError = "";
            inferredCount = 0;
            lastInferenceMs = 0f;
            thermalThrottled = false;
            engineReadyForGen = 0;
            runtimeAvailable = false;
            stateLabel = "starting";
            activeConfig = new SessionConfig(
                gen, appCtx, cleanUrl, parsedHeaders, headerScopeOrigin, strictOriginHeaders, engineKind,
                modelDir != null ? modelDir : "", languageHint != null ? languageHint : "auto",
                initialPlaybackMs, durationMs, lookaheadMs, numThreads);
            if (nativeEngineHandle != 0L) {
                NativeAsrJni.resolveBackend().cancelGeneration(nativeEngineHandle, composeFence(gen, epoch));
            }
            stateChanged.signalAll();
        } finally {
            stateLock.unlock();
        }
        safeLog("startSession gen=" + gen + " epoch=" + epoch + " lookaheadMs=" + clampLookahead(lookaheadMs));
        return gen;
    }

    private static boolean isTerminalState(String label) {
        return "runtime_missing".equals(label)
            || "model_init_failed".equals(label)
            || "error".equals(label)
            || "unsupported".equals(label);
    }

    private void updatePlaybackClockInternal(int generation, long playbackMs, boolean isPlaying) {
        if (generation <= 0 || generation != sessionGen.get()) return;
        long clampedMs = Math.max(0L, playbackMs);

        stateLock.lock();
        try {
            if (generation != sessionGen.get()) return;
            boolean prevPlaying = playbackPlaying;
            playbackPositionMs = clampedMs;
            playbackPlaying = isPlaying;

            if (!isPlaying && prevPlaying) {
                // Immediate pause cancellation (P1-03): discard queued pre-pause utterances & cancel in-flight infer.
                int nextEpoch = seekEpoch.incrementAndGet();
                utteranceQueue.clear();
                resumeNeedsSeek = true;
                if (!isTerminalState(stateLabel)) {
                    stateLabel = "paused";
                }
                if (nativeEngineHandle != 0L) {
                    NativeAsrJni.resolveBackend().cancelGeneration(nativeEngineHandle, composeFence(generation, nextEpoch));
                }
                stateChanged.signalAll();
            } else if (isPlaying && !prevPlaying) {
                if (resumeNeedsSeek) {
                    int nextEpoch = seekEpoch.incrementAndGet();
                    seekTargetMs = clampedMs;
                    seekPending = true;
                    resumeNeedsSeek = false;
                    decodeEos = false;
                    allInferredEos = false;
                    decodedUpToMs = -1L;
                    inferredSegmentStartMs = Math.max(0L, clampedMs - BACKFILL_MS);
                    inferredUpToMs = -1L;
                    hadInferenceError = false;
                    segmentHasInferenceGap = false;
                    utteranceQueue.clear();
                    if (nativeEngineHandle != 0L) {
                        NativeAsrJni.resolveBackend().cancelGeneration(nativeEngineHandle, composeFence(generation, nextEpoch));
                    }
                }
                stateChanged.signalAll();
            } else if (isPlaying) {
                SessionConfig cfg = activeConfig;
                if (cfg != null) {
                    long horizon = clampedMs + effectiveLookaheadMs(cfg);
                    boolean nearEnd = cfg.durationMs > 0L && horizon >= cfg.durationMs && !decodeEos;
                    if (nearEnd || decodedUpToMs < 0L || horizon - decodedUpToMs > WAKE_MARGIN_MS) {
                        stateChanged.signalAll();
                    }
                }
            }
        } finally {
            stateLock.unlock();
        }
    }

    private int notifyPauseInternal(int generation) {
        if (generation <= 0 || generation != sessionGen.get()) return 0;
        int nextEpoch;
        stateLock.lock();
        try {
            if (generation != sessionGen.get()) return 0;
            nextEpoch = seekEpoch.incrementAndGet();
            playbackPlaying = false;
            resumeNeedsSeek = true;
            utteranceQueue.clear();
            if (!isTerminalState(stateLabel)) {
                stateLabel = "paused";
            }
            if (nativeEngineHandle != 0L) {
                NativeAsrJni.resolveBackend().cancelGeneration(nativeEngineHandle, composeFence(generation, nextEpoch));
            }
            stateChanged.signalAll();
        } finally {
            stateLock.unlock();
        }
        return nextEpoch;
    }

    private int notifySeekInternal(int generation, long newPlaybackMs) {
        if (generation <= 0 || generation != sessionGen.get()) return 0;
        long clampedMs = Math.max(0L, newPlaybackMs);
        int nextEpoch;
        stateLock.lock();
        try {
            if (generation != sessionGen.get()) return 0;
            nextEpoch = seekEpoch.incrementAndGet();
            playbackPositionMs = clampedMs;
            seekTargetMs = clampedMs;
            seekPending = true;
            resumeNeedsSeek = false;
            decodeEos = false;
            allInferredEos = false;
            decodedUpToMs = -1L;
            inferredSegmentStartMs = Math.max(0L, clampedMs - BACKFILL_MS);
            inferredUpToMs = -1L;
            hadInferenceError = false;
            segmentHasInferenceGap = false;
            utteranceQueue.clear();
            outputQueue.clear();
            if (!isTerminalState(stateLabel)) {
                stateLabel = "seeking";
            }
            if (nativeEngineHandle != 0L) {
                NativeAsrJni.resolveBackend().cancelGeneration(nativeEngineHandle, composeFence(generation, nextEpoch));
            }
            stateChanged.signalAll();
        } finally {
            stateLock.unlock();
        }
        return nextEpoch;
    }

    private void stopSessionInternal() {
        stateLock.lock();
        try {
            sessionGen.incrementAndGet();
            seekEpoch.incrementAndGet();
            activeConfig = null;
            playbackPlaying = false;
            seekPending = false;
            resumeNeedsSeek = false;
            decodeEos = false;
            allInferredEos = false;
            engineReadyForGen = 0;
            decodedUpToMs = -1L;
            inferredUpToMs = -1L;
            segmentHasInferenceGap = false;
            utteranceQueue.clear();
            outputQueue.clear();
            stateLabel = "idle";
            if (nativeEngineHandle != 0L) {
                NativeAsrJni.resolveBackend().cancelGeneration(nativeEngineHandle, -1);
            }
            stateChanged.signalAll();
        } finally {
            stateLock.unlock();
        }
    }

    private void appendDrainedCuesLocked(StringBuilder sb, int generation) {
        sb.append('[');
        if (generation > 0 && generation == sessionGen.get()) {
            int curEpoch = seekEpoch.get();
            boolean first = true;
            CueResult item;
            while ((item = outputQueue.poll()) != null) {
                if (item.generation != generation || item.seekEpoch != curEpoch) continue;
                if (!first) sb.append(',');
                first = false;
                sb.append("{\"gen\":").append(item.generation)
                  .append(",\"seekEpoch\":").append(item.seekEpoch)
                  .append(",\"startMs\":").append(item.startMs)
                  .append(",\"endMs\":").append(item.endMs)
                  .append(",\"lang\":");
                appendJsonString(sb, item.language);
                sb.append(",\"text\":");
                appendJsonString(sb, item.text);
                sb.append('}');
            }
        }
        sb.append(']');
    }

    private void appendStatusLocked(StringBuilder sb) {
        sb.append("{\"state\":");
        appendJsonString(sb, stateLabel);
        sb.append(",\"generation\":").append(sessionGen.get())
          .append(",\"seekEpoch\":").append(seekEpoch.get())
          .append(",\"decodedUpToMs\":").append(decodedUpToMs)
          .append(",\"inferredSegmentStartMs\":").append(inferredSegmentStartMs)
          .append(",\"inferredUpToMs\":").append(inferredUpToMs)
          .append(",\"allInferredEos\":").append(allInferredEos ? "true" : "false")
          .append(",\"queuedUtterances\":").append(utteranceQueue.size())
          .append(",\"backend\":");
        appendJsonString(sb, backendStatus);
        sb.append(",\"runtimeAvailable\":").append(runtimeAvailable ? "true" : "false")
          .append(",\"inferredCount\":").append(inferredCount)
          .append(",\"lastInferenceMs\":").append(String.format(Locale.US, "%.1f", lastInferenceMs))
          .append(",\"thermalThrottled\":").append(thermalThrottled ? "true" : "false")
          .append(",\"error\":");
        appendJsonString(sb, lastError);
        sb.append('}');
    }

    private String drainResultsJsonInternal(int generation) {
        StringBuilder sb = new StringBuilder(256);
        stateLock.lock();
        try {
            appendDrainedCuesLocked(sb, generation);
        } finally {
            stateLock.unlock();
        }
        return sb.toString();
    }

    private String getStatusJsonInternal() {
        StringBuilder sb = new StringBuilder(320);
        stateLock.lock();
        try {
            appendStatusLocked(sb);
        } finally {
            stateLock.unlock();
        }
        return sb.toString();
    }

    private String pollSnapshotJsonInternal(int generation) {
        StringBuilder sb = new StringBuilder(512);
        stateLock.lock();
        try {
            sb.append("{\"cues\":");
            appendDrainedCuesLocked(sb, generation);
            sb.append(",\"status\":");
            appendStatusLocked(sb);
            sb.append('}');
        } finally {
            stateLock.unlock();
        }
        return sb.toString();
    }

    private static int composeFence(int gen, int epoch) {
        return ((gen & 0xFFFF) << 16) | (epoch & 0xFFFF);
    }

    private int effectiveLookaheadMs(SessionConfig cfg) {
        return thermalThrottled ? MIN_LOOKAHEAD_MS : cfg.lookaheadMs;
    }

    private void updateThermalGuard(Context ctx) {
        long now = System.currentTimeMillis();
        if (now - lastThermalCheckMs < 3000L) return;
        lastThermalCheckMs = now;
        if (ctx == null || Build.VERSION.SDK_INT < 29) {
            thermalThrottled = false;
            return;
        }
        try {
            PowerManager pm = (PowerManager) ctx.getSystemService(Context.POWER_SERVICE);
            if (pm != null) {
                int thermal = pm.getCurrentThermalStatus();
                thermalThrottled = thermal >= PowerManager.THERMAL_STATUS_SEVERE;
            }
        } catch (Throwable ignored) {}
    }

    private void decodeLoop() {
        trySetBackgroundThreadPriority();
        short[] chunkBuf = new short[CHUNK_WINDOW_SAMPLES];
        long[] bounds = new long[2];
        StreamingVad vad = new StreamingVad();

        while (true) {
            SessionConfig cfg = waitForActiveSession();
            if (cfg == null) continue;

            NativeAsrAudioDecoder.SourceDecoder decoder = null;
            int myGen = cfg.generation;
            int myEpoch = seekEpoch.get();
            boolean waitSessionEndAfterClose = false;
            vad.reset();

            try {
                decoder = decoderFactory.create();
                decoder.openScoped(cfg.appContext, cfg.sourceUrl, cfg.headers,
                    cfg.headerScopeOrigin, cfg.strictOriginHeaders);
                long startSeek = Math.max(0L, cfg.initialPlaybackMs - BACKFILL_MS);
                decoder.seekToMs(startSeek);

                // Re-verify session identity under lock before touching shared state (P1-04).
                stateLock.lock();
                try {
                    if (sessionGen.get() != myGen) continue;
                    myEpoch = seekEpoch.get();
                    decodedUpToMs = startSeek;
                    if (!isTerminalState(stateLabel)) {
                        stateLabel = playbackPlaying ? "running" : "paused";
                    }
                } finally {
                    stateLock.unlock();
                }

                while (sessionGen.get() == myGen) {
                    updateThermalGuard(cfg.appContext);

                    // Stop decoding immediately if runtime or model init failed (P0-01 / New P1).
                    if (isTerminalState(stateLabel)) {
                        waitSessionEndAfterClose = true;
                        break;
                    }

                    // Handle pending seek immediately before decoding more audio.
                    if (seekPending || seekEpoch.get() != myEpoch) {
                        long target;
                        stateLock.lock();
                        try {
                            if (sessionGen.get() != myGen) break;
                            myEpoch = seekEpoch.get();
                            target = Math.max(0L, seekTargetMs - BACKFILL_MS);
                            seekPending = false;
                            decodeEos = false;
                            allInferredEos = false;
                            decodedUpToMs = target;
                            if (!isTerminalState(stateLabel)) {
                                stateLabel = playbackPlaying ? "running" : "paused";
                            }
                        } finally {
                            stateLock.unlock();
                        }
                        vad.reset();
                        decoder.seekToMs(target);
                        continue;
                    }

                    // Enforce pause & 8-15s lookahead horizon without blocking tail EOS reachability (P1-02).
                    long targetHorizonMs;
                    stateLock.lock();
                    try {
                        while (sessionGen.get() == myGen && !seekPending && seekEpoch.get() == myEpoch && !isTerminalState(stateLabel)) {
                            if (!playbackPlaying) {
                                stateLabel = "paused";
                                stateChanged.awaitNanos(200_000_000L);
                                continue;
                            }
                            long rawHorizon = playbackPositionMs + effectiveLookaheadMs(cfg);
                            boolean horizonReachesDuration = cfg.durationMs > 0L && rawHorizon >= cfg.durationMs;
                            long horizon = horizonReachesDuration ? cfg.durationMs : rawHorizon;

                            // Only throttle when lookahead has NOT yet reached end-of-file; once within lookahead of EOF,
                            // keep decoding until the decoder returns -1 so the final utterance & EOS always flush!
                            if (!horizonReachesDuration && decodedUpToMs >= 0L && horizon - decodedUpToMs <= WAKE_MARGIN_MS) {
                                stateLabel = "ahead_ready";
                                stateChanged.awaitNanos(120_000_000L);
                                continue;
                            }
                            break;
                        }
                        if (sessionGen.get() != myGen || isTerminalState(stateLabel)) break;
                        if (seekPending || seekEpoch.get() != myEpoch) continue;
                        stateLabel = "running";
                        long rawH = playbackPositionMs + effectiveLookaheadMs(cfg);
                        targetHorizonMs = (cfg.durationMs > 0L && rawH >= cfg.durationMs) ? 0L : rawH;
                    } finally {
                        stateLock.unlock();
                    }

                    if (utteranceQueue.remainingCapacity() == 0) {
                        waitBrief(myGen, myEpoch, 50_000_000L);
                        continue;
                    }

                    final int capturedEpoch = myEpoch;
                    int decodedSamples = decoder.decodeWindowChunk(
                        chunkBuf, CHUNK_WINDOW_SAMPLES, targetHorizonMs, bounds,
                        () -> sessionGen.get() != myGen || seekEpoch.get() != capturedEpoch || seekPending || !playbackPlaying);

                    if (sessionGen.get() != myGen || seekEpoch.get() != myEpoch || seekPending || !playbackPlaying) {
                        vad.reset();
                        continue;
                    }

                    if (decodedSamples < 0) {
                        // True EOS: flush any pending continuous speech in stateful VAD.
                        final int eosGen = myGen;
                        final int eosEpoch = myEpoch;
                        vad.flush((sMs, eMs, uttPcm) -> enqueueUtterance(eosGen, eosEpoch, sMs, eMs, uttPcm));
                        stateLock.lock();
                        try {
                            if (sessionGen.get() == myGen && seekEpoch.get() == myEpoch && !seekPending) {
                                if (cfg.durationMs > 0L) decodedUpToMs = Math.max(decodedUpToMs, cfg.durationMs);
                                decodeEos = true;
                                updateInferredCompletionLocked(cfg);
                                stateChanged.signalAll();
                            }
                        } finally {
                            stateLock.unlock();
                        }
                        waitUntilSessionOrSeekChanges(myGen, myEpoch);
                        continue;
                    }

                    if (decodedSamples == 0) {
                        waitBrief(myGen, myEpoch, 40_000_000L);
                        continue;
                    }

                    long chunkStartMs = bounds[0];
                    long chunkEndMs = bounds[1];
                    final int chunkGen = myGen;
                    final int chunkEpoch = myEpoch;
                    final List<UtteranceTask> produced = new ArrayList<>(2);
                    vad.push(chunkBuf, decodedSamples, chunkStartMs, false,
                        (sMs, eMs, uttPcm) -> produced.add(new UtteranceTask(chunkGen, chunkEpoch, sMs, eMs, uttPcm)));

                    for (int i = 0; i < produced.size(); i++) {
                        UtteranceTask t = produced.get(i);
                        enqueueUtterance(t.generation, t.seekEpoch, t.startMs, t.endMs, t.pcm16);
                    }

                    stateLock.lock();
                    try {
                        if (sessionGen.get() == myGen && seekEpoch.get() == myEpoch && !seekPending) {
                            decodedUpToMs = Math.max(decodedUpToMs, chunkEndMs);
                            // Advance confirmed inference watermark across silent spans only when runtime is healthy and queue is clear (P1-05).
                            if (produced.isEmpty() && !vad.isInSpeech() && utteranceQueue.isEmpty()
                                && !inferBusy && engineReadyForGen == myGen && runtimeAvailable && !hadInferenceError) {
                                inferredUpToMs = Math.max(inferredUpToMs, chunkEndMs);
                            }
                        }
                    } finally {
                        stateLock.unlock();
                    }
                }
            } catch (NativeAsrAudioDecoder.UnsupportedSourceException uex) {
                stateLock.lock();
                try {
                    if (sessionGen.get() == myGen) {
                        lastError = uex.getMessage() != null ? uex.getMessage() : "unsupported_source";
                        stateLabel = "unsupported";
                        waitSessionEndAfterClose = true;
                    }
                } finally {
                    stateLock.unlock();
                }
            } catch (Throwable ex) {
                stateLock.lock();
                try {
                    if (sessionGen.get() == myGen) {
                        lastError = ex.getClass().getSimpleName() + (ex.getMessage() != null ? ": " + ex.getMessage() : "");
                        stateLabel = "error";
                        safeLog("Decode loop error: " + lastError);
                        waitSessionEndAfterClose = true;
                    }
                } finally {
                    stateLock.unlock();
                }
            } finally {
                // Always release MediaCodec & MediaExtractor IMMEDIATELY before waiting (P2-02).
                if (decoder != null) {
                    try { decoder.close(); } catch (Throwable ignored) {}
                }
            }

            if (waitSessionEndAfterClose) {
                waitUntilSessionChanges(myGen);
            }
        }
    }

    private void enqueueUtterance(int gen, int epoch, long startMs, long endMs, short[] pcm16) {
        if (pcm16 == null || pcm16.length < 1600 || endMs <= startMs) return;
        UtteranceTask task = new UtteranceTask(gen, epoch, startMs, endMs, pcm16);
        while (true) {
            boolean queued = false;
            boolean stillValid;
            stateLock.lock();
            try {
                stillValid = sessionGen.get() == gen && seekEpoch.get() == epoch && !seekPending && playbackPlaying;
                if (stillValid && utteranceQueue.offer(task)) {
                    queued = true;
                    stateChanged.signalAll();
                }
            } finally {
                stateLock.unlock();
            }
            if (queued || !stillValid) return;
            waitBrief(gen, epoch, 30_000_000L);
        }
    }

    private static boolean sameModelConfig(SessionConfig a, SessionConfig b) {
        return a != null && b != null
            && a.generation == b.generation
            && a.engineKind == b.engineKind
            && a.modelDir.equals(b.modelDir)
            && a.languageHint.equals(b.languageHint)
            && a.numThreads == b.numThreads;
    }

    private void inferLoop() {
        trySetBackgroundThreadPriority();
        long loadedHandle = 0L;
        int loadedKind = -1;
        String loadedModelDir = "";
        String loadedLang = "";
        int loadedThreads = 0;
        int loadedBoundGen = 0;

        while (true) {
            try {
                SessionConfig cfg = waitForActiveSession();
                if (cfg == null) {
                    if (loadedHandle != 0L) {
                        long toDestroy;
                        stateLock.lock();
                        try {
                            toDestroy = loadedHandle;
                            if (nativeEngineHandle == loadedHandle) nativeEngineHandle = 0L;
                            loadedHandle = 0L;
                            loadedKind = -1;
                            loadedModelDir = "";
                            loadedBoundGen = 0;
                        } finally {
                            stateLock.unlock();
                        }
                        NativeAsrJni.resolveBackend().destroyEngine(toDestroy);
                    }
                    continue;
                }

                NativeAsrJni.Backend backend = NativeAsrJni.resolveBackend();
                boolean needReload = loadedHandle == 0L
                    || loadedKind != cfg.engineKind
                    || !loadedModelDir.equals(cfg.modelDir)
                    || !loadedLang.equals(cfg.languageHint)
                    || loadedThreads != cfg.numThreads;

                if (needReload) {
                    if (loadedHandle != 0L) {
                        long toDestroy;
                        stateLock.lock();
                        try {
                            toDestroy = loadedHandle;
                            if (nativeEngineHandle == loadedHandle) nativeEngineHandle = 0L;
                            loadedHandle = 0L;
                            loadedBoundGen = 0;
                        } finally {
                            stateLock.unlock();
                        }
                        backend.destroyEngine(toDestroy);
                    }

                    long created = backend.createEngine(cfg.engineKind, cfg.modelDir, cfg.languageHint, cfg.numThreads);
                    String status = backend.getBackendStatus(created);
                    boolean rtOk = backend.isRuntimeAvailable();
                    boolean engReady = rtOk && created != 0L && backend.isEngineReady(created);
                    boolean discardCreated = false;
                    boolean staleSession = false;

                    // Publish handle & bind fence atomically ONLY if current session still matches cfg (P0-02, P1-04, New P1).
                    stateLock.lock();
                    try {
                        SessionConfig currentCfg = activeConfig;
                        if (!sameModelConfig(currentCfg, cfg)) {
                            discardCreated = true;
                            staleSession = true;
                        } else if (!rtOk) {
                            discardCreated = true;
                            backendStatus = status;
                            runtimeAvailable = false;
                            engineReadyForGen = 0;
                            stateLabel = "runtime_missing";
                            lastError = "asr_runtime_unavailable:" + status;
                            utteranceQueue.clear();
                            stateChanged.signalAll();
                        } else if (!engReady) {
                            discardCreated = true;
                            backendStatus = status;
                            runtimeAvailable = true;
                            engineReadyForGen = 0;
                            stateLabel = "model_init_failed";
                            lastError = "model_init_failed:" + status;
                            utteranceQueue.clear();
                            stateChanged.signalAll();
                        } else {
                            loadedHandle = created;
                            nativeEngineHandle = created;
                            loadedKind = cfg.engineKind;
                            loadedModelDir = cfg.modelDir;
                            loadedLang = cfg.languageHint;
                            loadedThreads = cfg.numThreads;
                            loadedBoundGen = currentCfg.generation;
                            backendStatus = status;
                            runtimeAvailable = true;
                            engineReadyForGen = currentCfg.generation;
                            backend.cancelGeneration(created, composeFence(currentCfg.generation, seekEpoch.get()));
                            if (decodeEos) {
                                updateInferredCompletionLocked(currentCfg);
                            }
                        }
                    } finally {
                        stateLock.unlock();
                    }

                    if (discardCreated) {
                        if (created != 0L) backend.destroyEngine(created);
                        if (!staleSession) {
                            waitUntilSessionChanges(cfg.generation);
                        }
                        continue;
                    }
                } else if (loadedBoundGen != cfg.generation && loadedHandle != 0L) {
                    // Reusing existing model handle across a new session: verify session identity, runtime & engine readiness (P1-04).
                    boolean rtOk = backend.isRuntimeAvailable();
                    boolean engReady = rtOk && backend.isEngineReady(loadedHandle);
                    boolean waitEnd = false;
                    boolean staleSession = false;
                    stateLock.lock();
                    try {
                        SessionConfig cur = activeConfig;
                        if (!sameModelConfig(cur, cfg)) {
                            staleSession = true;
                        } else if (!rtOk) {
                            runtimeAvailable = false;
                            engineReadyForGen = 0;
                            stateLabel = "runtime_missing";
                            lastError = "asr_runtime_unavailable:" + backendStatus;
                            utteranceQueue.clear();
                            stateChanged.signalAll();
                            waitEnd = true;
                        } else if (!engReady) {
                            runtimeAvailable = true;
                            engineReadyForGen = 0;
                            stateLabel = "model_init_failed";
                            lastError = "model_init_failed:" + backendStatus;
                            utteranceQueue.clear();
                            stateChanged.signalAll();
                            waitEnd = true;
                        } else {
                            loadedBoundGen = cur.generation;
                            runtimeAvailable = true;
                            engineReadyForGen = cur.generation;
                            backend.cancelGeneration(loadedHandle, composeFence(cur.generation, seekEpoch.get()));
                            if (decodeEos) {
                                updateInferredCompletionLocked(cur);
                            }
                        }
                    } finally {
                        stateLock.unlock();
                    }
                    if (staleSession) continue;
                    if (waitEnd) {
                        waitUntilSessionChanges(cfg.generation);
                        continue;
                    }
                }

                // Atomically poll next task AND mark inferBusy=true under stateLock so decodeLoop can NEVER
                // declare allInferredEos while an utterance is dequeued or mid-flight (P1-05).
                UtteranceTask task = null;
                boolean shouldWaitTerminal = false;
                boolean staleCfg = false;
                stateLock.lock();
                try {
                    SessionConfig cur = activeConfig;
                    if (!sameModelConfig(cur, cfg)) {
                        staleCfg = true;
                    } else if (isTerminalState(stateLabel) || engineReadyForGen != cfg.generation || !runtimeAvailable) {
                        shouldWaitTerminal = true;
                    } else {
                        while (true) {
                            UtteranceTask candidate = utteranceQueue.poll();
                            if (candidate == null) {
                                if (sessionGen.get() == cfg.generation && decodeEos) {
                                    updateInferredCompletionLocked(cfg);
                                }
                                break;
                            }
                            if (candidate.generation == sessionGen.get()
                                    && candidate.seekEpoch == seekEpoch.get()
                                    && !seekPending
                                    && playbackPlaying) {
                                task = candidate;
                                inferBusy = true;
                                break;
                            }
                        }
                    }
                } finally {
                    stateLock.unlock();
                }

                if (staleCfg) continue;
                if (shouldWaitTerminal) {
                    waitUntilSessionChanges(cfg.generation);
                    continue;
                }
                if (task == null) {
                    waitBrief(cfg.generation, seekEpoch.get(), 80_000_000L);
                    continue;
                }

                NativeAsrJni.RecognitionOutcome outcome = null;
                float elapsedMs = 0f;
                Throwable inferEx = null;
                try {
                    long t0 = System.nanoTime();
                    int fence = composeFence(task.generation, task.seekEpoch);
                    outcome = backend.recognizeUtterance(loadedHandle, task.pcm16, task.pcm16.length, fence);
                    elapsedMs = (System.nanoTime() - t0) / 1_000_000f;
                } catch (Throwable ex) {
                    inferEx = ex;
                }

                // Atomically commit output cue, advance inferredUpToMs, clear inferBusy, and update EOS under stateLock (P1-05).
                stateLock.lock();
                try {
                    inferBusy = false;
                    boolean stillValid = task.generation == sessionGen.get()
                        && task.seekEpoch == seekEpoch.get()
                        && !seekPending
                        && playbackPlaying;
                    if (inferEx != null) {
                        if (stillValid) {
                            hadInferenceError = true;
                            segmentHasInferenceGap = true;
                            lastError = "infer_error:" + inferEx.getClass().getSimpleName();
                        }
                        safeLog("Infer error: " + inferEx.getClass().getSimpleName());
                    } else if (stillValid && outcome != null && !outcome.cancelled) {
                        if (outcome.runtimeMissing) {
                            runtimeAvailable = false;
                            engineReadyForGen = 0;
                            backendStatus = "runtime_missing";
                            stateLabel = "runtime_missing";
                            lastError = outcome.error.isEmpty() ? "native_asr_runtime_missing" : outcome.error;
                            utteranceQueue.clear();
                            stateChanged.signalAll();
                        } else if (!outcome.ok) {
                            hadInferenceError = true;
                            segmentHasInferenceGap = true;
                            if (!outcome.error.isEmpty()) lastError = outcome.error;
                        } else {
                            lastInferenceMs = elapsedMs;
                            inferredCount++;
                            String text = outcome.text != null ? outcome.text.trim() : "";
                            if (!text.isEmpty()) {
                                while (outputQueue.size() >= MAX_OUTPUT_CUES) {
                                    outputQueue.poll();
                                }
                                outputQueue.offer(new CueResult(
                                    task.generation, task.seekEpoch, task.startMs, task.endMs, outcome.language, text));
                            }
                            if (!segmentHasInferenceGap) {
                                inferredUpToMs = Math.max(inferredUpToMs, task.endMs);
                            }
                            if (decodeEos) {
                                updateInferredCompletionLocked(cfg);
                            }
                        }
                    }
                } finally {
                    stateLock.unlock();
                }

                if (thermalThrottled) {
                    waitBrief(task.generation, task.seekEpoch, 40_000_000L);
                }
            } catch (Throwable ex) {
                // Never allow the singleton inference worker to die permanently (P2-02).
                stateLock.lock();
                try {
                    inferBusy = false;
                    hadInferenceError = true;
                    segmentHasInferenceGap = true;
                    lastError = "infer_error:" + ex.getClass().getSimpleName();
                } finally {
                    stateLock.unlock();
                }
                safeLog("Infer loop recovered from error: " + lastError);
                try { Thread.sleep(100L); } catch (InterruptedException ignored) {}
            }
        }
    }

    private void updateInferredCompletionLocked(SessionConfig cfg) {
        if (cfg == null || !decodeEos || !utteranceQueue.isEmpty() || inferBusy) return;
        if (engineReadyForGen != cfg.generation || !runtimeAvailable || hadInferenceError) return;
        if (cfg != null && cfg.durationMs > 0L) {
            inferredUpToMs = Math.max(inferredUpToMs, cfg.durationMs);
        } else if (decodedUpToMs > 0L) {
            inferredUpToMs = Math.max(inferredUpToMs, decodedUpToMs);
        }
        allInferredEos = true;
        stateLabel = "eos";
    }

    private SessionConfig waitForActiveSession() {
        stateLock.lock();
        try {
            while (activeConfig == null) {
                try {
                    stateChanged.awaitNanos(250_000_000L);
                } catch (InterruptedException ignored) {}
                if (activeConfig == null) return null;
            }
            return activeConfig;
        } finally {
            stateLock.unlock();
        }
    }

    private void waitBrief(int expectedGen, int expectedEpoch, long nanos) {
        stateLock.lock();
        try {
            if (sessionGen.get() == expectedGen && seekEpoch.get() == expectedEpoch && !seekPending) {
                try { stateChanged.awaitNanos(nanos); } catch (InterruptedException ignored) {}
            }
        } finally {
            stateLock.unlock();
        }
    }

    private void waitUntilSessionChanges(int expectedGen) {
        stateLock.lock();
        try {
            while (sessionGen.get() == expectedGen) {
                try { stateChanged.awaitNanos(250_000_000L); } catch (InterruptedException ignored) {}
            }
        } finally {
            stateLock.unlock();
        }
    }

    private void waitUntilSessionOrSeekChanges(int expectedGen, int expectedEpoch) {
        stateLock.lock();
        try {
            while (sessionGen.get() == expectedGen && seekEpoch.get() == expectedEpoch && !seekPending) {
                try { stateChanged.awaitNanos(250_000_000L); } catch (InterruptedException ignored) {}
            }
        } finally {
            stateLock.unlock();
        }
    }

    private static void trySetBackgroundThreadPriority() {
        try {
            Process.setThreadPriority(Process.THREAD_PRIORITY_BACKGROUND);
        } catch (Throwable ignored) {}
    }

    private static Map<String, String> parseHeadersSafe(String headersJson) {
        if (headersJson == null) return Collections.emptyMap();
        String trimmed = headersJson.trim();
        if (trimmed.isEmpty() || "{}".equals(trimmed)) return Collections.emptyMap();
        try {
            return ExternalLaunchParser.parseHeadersJson(trimmed);
        } catch (Throwable ignored) {
            Map<String, String> fallback = new LinkedHashMap<>();
            if (trimmed.startsWith("{") && trimmed.endsWith("}")) {
                String body = trimmed.substring(1, trimmed.length() - 1).trim();
                if (!body.isEmpty()) {
                    for (String pair : body.split(",")) {
                        int colon = pair.indexOf(':');
                        if (colon <= 0) continue;
                        String k = stripQuotes(pair.substring(0, colon).trim());
                        String v = stripQuotes(pair.substring(colon + 1).trim());
                        if (!k.isEmpty()) fallback.put(k, v);
                    }
                }
            }
            return fallback;
        }
    }

    private static String stripQuotes(String s) {
        if (s.length() >= 2 && s.startsWith("\"") && s.endsWith("\"")) {
            return s.substring(1, s.length() - 1);
        }
        return s;
    }

    private static void safeLog(String msg) {
        try { Log.i(TAG, msg); } catch (Throwable ignored) {}
    }

    private static void appendJsonString(StringBuilder sb, String s) {
        sb.append('"');
        if (s != null) {
            for (int i = 0; i < s.length(); i++) {
                char c = s.charAt(i);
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
                            sb.append(String.format(Locale.US, "\\u%04x", (int) c));
                        } else {
                            sb.append(c);
                        }
                        break;
                }
            }
        }
        sb.append('"');
    }
}
