package com.abplayer.xr;

import android.content.Context;
import android.media.AudioFormat;
import android.media.MediaCodec;
import android.media.MediaExtractor;
import android.media.MediaFormat;
import android.net.Uri;
import android.util.Log;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Arrays;
import java.util.Comparator;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import okhttp3.Call;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;
import okhttp3.ResponseBody;

/**
 * Single-pass audio downloader + offline MediaExtractor/MediaCodec whole-song score scanner.
 *
 * Online progressive tracks are downloaded once into a bounded LRU cache so the scanner and
 * ExoPlayer share the exact same local file (never opening duplicate upstream connections).
 * Computed ABMS v1 scores are persisted in a small disk cache keyed by logical track key so
 * replays resolve in milliseconds.
 */
final class MusicScoreScanner {
    static final int STATE_NONE = 0;
    static final int STATE_DOWNLOADING = 1;
    static final int STATE_SCANNING = 2;
    static final int STATE_READY = 3;
    static final int STATE_UNSUPPORTED = 4;
    static final int STATE_FAILED = -1;
    static final int STATE_CANCELLED = -2;

    private static final String TAG = "MusicScoreScanner";
    private static final long AUDIO_CACHE_MAX_BYTES = 300L * 1024L * 1024L;
    private static final long SCORE_CACHE_MAX_BYTES = 32L * 1024L * 1024L;
    private static final long MAX_SINGLE_AUDIO_BYTES = 128L * 1024L * 1024L;
    private static final long MAX_DECODE_WALL_MS = 28_000L;
    private static final int MAX_RETAINED_JOBS = 12;

    private static final ExecutorService PRIMARY_EXEC = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "ABPlayer-ScoreScan");
        t.setPriority(Thread.NORM_PRIORITY - 1);
        t.setDaemon(true);
        return t;
    });

    private static final ExecutorService PREFETCH_EXEC = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "ABPlayer-ScorePrefetch");
        t.setPriority(Thread.MIN_PRIORITY + 1);
        t.setDaemon(true);
        return t;
    });

    private static final OkHttpClient DOWNLOAD_HTTP = new OkHttpClient.Builder()
        .connectTimeout(12, TimeUnit.SECONDS)
        .readTimeout(25, TimeUnit.SECONDS)
        .followRedirects(true)
        .build();

    private static final AtomicInteger NEXT_JOB_ID = new AtomicInteger(1);
    private static final ConcurrentHashMap<Integer, Job> JOBS = new ConcurrentHashMap<>();
    private static final ConcurrentHashMap<String, Job> IN_FLIGHT_BY_KEY = new ConcurrentHashMap<>();
    private static volatile String activePlaybackPath = "";

    private static final class Job {
        final int id;
        final String keyHash;
        final String url;
        final String mime;
        final String headerJson;
        volatile boolean prefetch;
        final AtomicBoolean cancelled = new AtomicBoolean(false);
        volatile Call activeCall;
        volatile int state = STATE_DOWNLOADING;
        volatile float progress = 0f;
        volatile String playbackUrl = "";
        volatile byte[] scoreBytes = null;
        volatile String error = "";

        Job(int id, String keyHash, String url, String mime, String headerJson, boolean prefetch) {
            this.id = id;
            this.keyHash = keyHash;
            this.url = url;
            this.mime = mime != null ? mime : "";
            this.headerJson = headerJson != null ? headerJson : "";
            this.prefetch = prefetch;
            this.playbackUrl = url != null ? url : "";
        }

        void cancel() {
            if (cancelled.compareAndSet(false, true)) {
                Call c = activeCall;
                if (c != null) {
                    try { c.cancel(); } catch (Throwable ignored) {}
                }
                if (state == STATE_DOWNLOADING || state == STATE_SCANNING) {
                    state = STATE_CANCELLED;
                }
            }
        }
    }

    private MusicScoreScanner() {}

    static void setActivePlaybackPath(String path) {
        activePlaybackPath = path != null ? path : "";
    }

    static int prepare(Context context, String cacheKey, String url, String mime, String headerJson, boolean prefetch) {
        if (context == null || url == null || url.trim().isEmpty()) return 0;
        String cleanUrl = url.trim();
        String keySeed = (cacheKey != null && !cacheKey.trim().isEmpty()) ? cacheKey.trim() : cleanUrl;
        String keyHash = sha256Hex(keySeed);

        // Reuse an in-flight or already completed job for the exact same logical key (e.g. prefetch -> play).
        Job existing = IN_FLIGHT_BY_KEY.get(keyHash);
        if (existing != null && !existing.cancelled.get()
                && existing.state != STATE_FAILED && existing.state != STATE_CANCELLED) {
            boolean readyFileGone = existing.state == STATE_READY
                && !ExternalLaunchParser.extractOrigin(existing.url).isEmpty()
                && (existing.playbackUrl == null || !new File(existing.playbackUrl).isFile());
            if (!readyFileGone) {
                if (!prefetch) existing.prefetch = false;
                return existing.id;
            }
            IN_FLIGHT_BY_KEY.remove(keyHash, existing);
        }

        trimRetainedJobs();
        int id = NEXT_JOB_ID.getAndIncrement();
        Job job = new Job(id, keyHash, cleanUrl, mime, headerJson, prefetch);
        JOBS.put(id, job);
        IN_FLIGHT_BY_KEY.put(keyHash, job);

        Context appCtx = context.getApplicationContext();
        ExecutorService exec = prefetch ? PREFETCH_EXEC : PRIMARY_EXEC;
        exec.execute(() -> runJob(appCtx, job));
        return id;
    }

    static int state(int jobId) {
        Job j = JOBS.get(jobId);
        return j != null ? j.state : STATE_NONE;
    }

    static float progress(int jobId) {
        Job j = JOBS.get(jobId);
        return j != null ? j.progress : 0f;
    }

    static String playbackUrl(int jobId) {
        Job j = JOBS.get(jobId);
        return j != null && j.playbackUrl != null ? j.playbackUrl : "";
    }

    static byte[] scoreBytes(int jobId) {
        Job j = JOBS.get(jobId);
        return j != null ? j.scoreBytes : null;
    }

    static String error(int jobId) {
        Job j = JOBS.get(jobId);
        return j != null && j.error != null ? j.error : "";
    }

    static void cancel(int jobId) {
        Job j = JOBS.get(jobId);
        if (j != null) {
            j.cancel();
            IN_FLIGHT_BY_KEY.remove(j.keyHash, j);
        }
    }

    static void cancelPrefetches() {
        cancelPrefetchesExcept(null);
    }

    static void cancelPrefetchesExcept(String keepCacheKey) {
        String keepHash = (keepCacheKey != null && !keepCacheKey.trim().isEmpty())
            ? sha256Hex(keepCacheKey.trim())
            : "";
        for (Job j : JOBS.values()) {
            if (j.prefetch && (keepHash.isEmpty() || !keepHash.equals(j.keyHash))) {
                j.cancel();
                IN_FLIGHT_BY_KEY.remove(j.keyHash, j);
            }
        }
    }

    private static void trimRetainedJobs() {
        if (JOBS.size() <= MAX_RETAINED_JOBS) return;
        int cutoff = NEXT_JOB_ID.get() - MAX_RETAINED_JOBS;
        for (Map.Entry<Integer, Job> e : JOBS.entrySet()) {
            Job j = e.getValue();
            if (e.getKey() < cutoff && j.state != STATE_DOWNLOADING && j.state != STATE_SCANNING) {
                JOBS.remove(e.getKey(), j);
                IN_FLIGHT_BY_KEY.remove(j.keyHash, j);
            }
        }
    }

    private static void runJob(Context context, Job job) {
        long t0 = System.currentTimeMillis();
        try {
            if (job.cancelled.get()) {
                job.state = STATE_CANCELLED;
                return;
            }
            if (isAdaptiveStream(job.url, job.mime)) {
                job.playbackUrl = job.url;
                job.state = STATE_UNSUPPORTED;
                return;
            }

            File audioDir = new File(context.getCacheDir(), "abp_music_audio");
            File scoreDir = new File(context.getCacheDir(), "abp_music_score");
            if (!audioDir.exists()) audioDir.mkdirs();
            if (!scoreDir.exists()) scoreDir.mkdirs();

            File scoreFile = new File(scoreDir, job.keyHash + ".abms2b");
            String origin = ExternalLaunchParser.extractOrigin(job.url);
            boolean isRemote = !origin.isEmpty();

            // 1. Resolve local or cached audio file.
            File localAudio = null;
            if (isRemote) {
                localAudio = findCachedAudio(audioDir, job.keyHash);
                if (localAudio != null && localAudio.length() > 0L) {
                    localAudio.setLastModified(System.currentTimeMillis());
                    job.playbackUrl = localAudio.getAbsolutePath();
                    job.progress = 0.65f;
                } else {
                    job.state = STATE_DOWNLOADING;
                    localAudio = downloadToCache(audioDir, job, origin);
                    if (job.cancelled.get()) {
                        job.state = STATE_CANCELLED;
                        return;
                    }
                    if (localAudio == null || !localAudio.exists() || localAudio.length() <= 0L) {
                        if (job.state != STATE_UNSUPPORTED && job.state != STATE_CANCELLED) {
                            job.state = STATE_FAILED;
                            if (job.error == null || job.error.isEmpty()) job.error = "audio download failed";
                        }
                        return;
                    }
                    job.playbackUrl = localAudio.getAbsolutePath();
                    job.progress = 0.65f;
                    pruneCacheDir(audioDir, AUDIO_CACHE_MAX_BYTES, localAudio.getAbsolutePath());
                }
            } else {
                job.playbackUrl = job.url;
                job.progress = 0.10f;
            }

            // 2. Fast path: score disk cache hit (validates ABMS header magic).
            byte[] cachedScore = readValidScoreFile(scoreFile);
            if (cachedScore != null) {
                scoreFile.setLastModified(System.currentTimeMillis());
                job.scoreBytes = cachedScore;
                job.progress = 1f;
                job.state = STATE_READY;
                logScoreSummary(job, cachedScore, System.currentTimeMillis() - t0, true);
                return;
            }

            if (job.cancelled.get()) {
                job.state = STATE_CANCELLED;
                return;
            }

            // 3. Offline fast decode + whole-song score analysis.
            job.state = STATE_SCANNING;
            String scanTarget = localAudio != null ? localAudio.getAbsolutePath() : job.url;
            byte[] computed = scanOffline(context, scanTarget, job, isRemote ? 0.65f : 0.10f);
            if (job.cancelled.get()) {
                job.state = STATE_CANCELLED;
                return;
            }
            if (computed == null || computed.length < MusicScoreAnalyzer.HEADER_BYTES) {
                job.state = STATE_FAILED;
                if (job.error == null || job.error.isEmpty()) job.error = "score decode failed";
                return;
            }

            writeScoreFile(scoreFile, computed);
            pruneCacheDir(scoreDir, SCORE_CACHE_MAX_BYTES, scoreFile.getAbsolutePath());
            job.scoreBytes = computed;
            job.progress = 1f;
            job.state = STATE_READY;
            logScoreSummary(job, computed, System.currentTimeMillis() - t0, false);
        } catch (Throwable ex) {
            if (job.cancelled.get()) {
                job.state = STATE_CANCELLED;
            } else {
                job.error = ex.getClass().getSimpleName() + (ex.getMessage() != null ? ": " + ex.getMessage() : "");
                job.state = STATE_FAILED;
                Log.w(TAG, "Score prepare failed (" + job.keyHash.substring(0, 8) + "): " + job.error);
            }
        } finally {
            job.activeCall = null;
            if (job.state == STATE_FAILED || job.state == STATE_CANCELLED) {
                IN_FLIGHT_BY_KEY.remove(job.keyHash, job);
            }
        }
    }

    private static void logScoreSummary(Job job, byte[] data, long elapsedMs, boolean cacheHit) {
        if (data == null || data.length < MusicScoreAnalyzer.HEADER_BYTES) return;
        ByteBuffer hdr = ByteBuffer.wrap(data, 0, MusicScoreAnalyzer.HEADER_BYTES).order(ByteOrder.LITTLE_ENDIAN);
        hdr.position(8);
        int durMs = hdr.getInt();
        hdr.getInt(); // hop
        int frames = hdr.getInt();
        float bpm = hdr.getFloat();
        hdr.getFloat(); // phase
        float conf = hdr.getFloat();
        int beats = hdr.getShort() & 0xFFFF;
        int sections = hdr.getShort() & 0xFFFF;
        int cues = hdr.getShort() & 0xFFFF;
        Log.i(TAG, String.format(Locale.US,
            "Score ready (%s, %dms, cache=%b, prefetch=%b): dur=%dms bpm=%.1f conf=%.2f frames=%d beats=%d sections=%d cues=%d",
            job.keyHash.substring(0, 8), elapsedMs, cacheHit, job.prefetch, durMs, bpm, conf, frames, beats, sections, cues));
    }

    private static boolean isAdaptiveStream(String url, String mime) {
        String m = mime != null ? mime.toLowerCase(Locale.ROOT) : "";
        if (m.contains("mpegurl") || m.contains("dash+xml")) return true;
        String u = url != null ? url.toLowerCase(Locale.ROOT) : "";
        return u.contains(".m3u8") || u.contains(".mpd");
    }

    private static File findCachedAudio(File audioDir, String keyHash) {
        String prefix = keyHash + ".";
        File[] files = audioDir.listFiles();
        if (files == null) return null;
        for (File f : files) {
            if (f.isFile() && f.getName().startsWith(prefix) && !f.getName().endsWith(".tmp")) {
                return f;
            }
        }
        return null;
    }

    private static File downloadToCache(File audioDir, Job job, String origin) throws IOException {
        Map<String, String> headers = ExternalLaunchParser.parseHeadersJson(job.headerJson);
        OkHttpClient client = DOWNLOAD_HTTP.newBuilder().addNetworkInterceptor(chain -> {
            Request req = chain.request();
            Request.Builder next = req.newBuilder();
            for (Map.Entry<String, String> h : headers.entrySet()) {
                next.removeHeader(h.getKey());
                if (ExternalLaunchParser.isSameOrigin(origin, req.url().toString()) &&
                    ExternalLaunchParser.isHeaderAllowedForTarget(h.getKey(), true, origin, req.url().toString())) {
                    next.header(h.getKey(), h.getValue());
                }
            }
            return chain.proceed(next.build());
        }).build();

        Request req = new Request.Builder().url(job.url).get().build();
        Call call = client.newCall(req);
        job.activeCall = call;

        try (Response resp = call.execute()) {
            if (!resp.isSuccessful()) {
                job.error = "HTTP " + resp.code();
                return null;
            }
            String ct = resp.header("Content-Type", "");
            if (ct != null && (ct.toLowerCase(Locale.ROOT).contains("mpegurl") || ct.toLowerCase(Locale.ROOT).contains("dash+xml"))) {
                job.state = STATE_UNSUPPORTED;
                return null;
            }
            ResponseBody body = resp.body();
            if (body == null) {
                job.error = "empty response body";
                return null;
            }
            long expected = body.contentLength();
            if (expected > MAX_SINGLE_AUDIO_BYTES) {
                job.state = STATE_UNSUPPORTED;
                job.error = "audio exceeds cache cap";
                return null;
            }

            String ext = inferExtension(ct, job.url);
            File tmp = new File(audioDir, job.keyHash + "." + job.id + ".tmp");
            File dst = new File(audioDir, job.keyHash + ext);
            byte[] buf = new byte[32768];
            long written = 0L;
            boolean ok = false;
            try (InputStream in = body.byteStream(); FileOutputStream out = new FileOutputStream(tmp)) {
                int read;
                while ((read = in.read(buf)) >= 0) {
                    if (job.cancelled.get()) {
                        job.state = STATE_CANCELLED;
                        return null;
                    }
                    if (read == 0) continue;
                    written += read;
                    if (written > MAX_SINGLE_AUDIO_BYTES) {
                        job.state = STATE_UNSUPPORTED;
                        job.error = "audio exceeds cache cap";
                        return null;
                    }
                    out.write(buf, 0, read);
                    if (expected > 0L) {
                        float dlFrac = Math.min(1f, (float) written / (float) expected);
                        job.progress = dlFrac * 0.65f;
                    } else {
                        // Asymptotic progress hint when Content-Length is omitted.
                        job.progress = Math.min(0.60f, (float) (1.0 - Math.exp(-written / (6.0 * 1024.0 * 1024.0))) * 0.60f);
                    }
                }
                out.flush();
                ok = written > 0L && (expected <= 0L || written == expected);
            } finally {
                if (!ok) {
                    tmp.delete();
                }
            }
            if (!ok) {
                job.error = "incomplete audio download";
                return null;
            }
            if (dst.exists() && !dst.getAbsolutePath().equals(activePlaybackPath)) {
                dst.delete();
            }
            if (!tmp.renameTo(dst)) {
                // Fallback if rename races with another thread writing the same key.
                tmp.delete();
                if (dst.exists() && dst.length() > 0L) return dst;
                job.error = "cache commit failed";
                return null;
            }
            return dst;
        }
    }

    private static byte[] scanOffline(Context context, String source, Job job, float progressBase) throws IOException {
        MediaExtractor extractor = new MediaExtractor();
        MediaCodec codec = null;
        try {
            if (source.startsWith("content://")) {
                extractor.setDataSource(context, Uri.parse(source), null);
            } else if (source.startsWith("file://")) {
                String path = Uri.parse(source).getPath();
                if (path == null || path.isEmpty()) throw new IOException("empty file URI");
                extractor.setDataSource(path);
            } else {
                extractor.setDataSource(source);
            }

            int audioTrack = -1;
            MediaFormat format = null;
            String mime = "";
            int trackCount = extractor.getTrackCount();
            for (int i = 0; i < trackCount; i++) {
                MediaFormat f = extractor.getTrackFormat(i);
                String m = f.getString(MediaFormat.KEY_MIME);
                if (m != null && m.startsWith("audio/")) {
                    audioTrack = i;
                    format = f;
                    mime = m;
                    break;
                }
            }
            if (audioTrack < 0 || format == null) {
                job.error = "no audio track";
                return null;
            }
            extractor.selectTrack(audioTrack);

            long durationUs = format.containsKey(MediaFormat.KEY_DURATION) ? format.getLong(MediaFormat.KEY_DURATION) : 0L;
            int sampleRate = format.containsKey(MediaFormat.KEY_SAMPLE_RATE) ? format.getInteger(MediaFormat.KEY_SAMPLE_RATE) : 48000;
            int channels = format.containsKey(MediaFormat.KEY_CHANNEL_COUNT) ? format.getInteger(MediaFormat.KEY_CHANNEL_COUNT) : 2;
            int pcmEncoding = format.containsKey(MediaFormat.KEY_PCM_ENCODING)
                ? format.getInteger(MediaFormat.KEY_PCM_ENCODING)
                : AudioFormat.ENCODING_PCM_16BIT;

            MusicScoreAnalyzer analyzer = new MusicScoreAnalyzer();
            long deadline = System.currentTimeMillis() + MAX_DECODE_WALL_MS;

            // Fast path for uncompressed WAV/PCM without allocating a MediaCodec slot.
            if ("audio/raw".equals(mime) && (pcmEncoding == AudioFormat.ENCODING_PCM_16BIT || pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT)) {
                ByteBuffer rawBuf = ByteBuffer.allocateDirect(65536).order(ByteOrder.LITTLE_ENDIAN);
                boolean isFloat = pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT;
                while (!job.cancelled.get()) {
                    if (System.currentTimeMillis() > deadline) {
                        job.error = "raw decode timeout";
                        return null;
                    }
                    rawBuf.clear();
                    int read = extractor.readSampleData(rawBuf, 0);
                    if (read < 0) break;
                    long ptsUs = extractor.getSampleTime();
                    rawBuf.position(0).limit(read);
                    analyzer.observePcm(rawBuf, channels, sampleRate, isFloat, ptsUs);
                    updateScanProgress(job, progressBase, ptsUs, durationUs);
                    extractor.advance();
                }
                return job.cancelled.get() ? null : analyzer.finish();
            }

            codec = MediaCodec.createDecoderByType(mime);
            codec.configure(format, null, null, 0);
            codec.start();

            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
            boolean inputEos = false;
            boolean outputEos = false;
            boolean isFloat = pcmEncoding == AudioFormat.ENCODING_PCM_FLOAT;
            int idleLoops = 0;

            while (!outputEos && !job.cancelled.get()) {
                if (System.currentTimeMillis() > deadline) {
                    job.error = "codec decode timeout";
                    return null;
                }

                boolean progressed = false;
                if (!inputEos) {
                    int inIdx = codec.dequeueInputBuffer(4000);
                    if (inIdx >= 0) {
                        progressed = true;
                        ByteBuffer inBuf = codec.getInputBuffer(inIdx);
                        if (inBuf != null) {
                            inBuf.clear();
                            int sampleSize = extractor.readSampleData(inBuf, 0);
                            if (sampleSize < 0) {
                                codec.queueInputBuffer(inIdx, 0, 0, 0L, MediaCodec.BUFFER_FLAG_END_OF_STREAM);
                                inputEos = true;
                            } else {
                                long ptsUs = extractor.getSampleTime();
                                codec.queueInputBuffer(inIdx, 0, sampleSize, ptsUs, 0);
                                extractor.advance();
                            }
                        }
                    }
                }

                for (int drain = 0; drain < 8; drain++) {
                    int outIdx = codec.dequeueOutputBuffer(info, drain == 0 ? 4000 : 0);
                    if (outIdx >= 0) {
                        progressed = true;
                        ByteBuffer outBuf = codec.getOutputBuffer(outIdx);
                        if (outBuf != null && info.size > 0) {
                            outBuf.position(info.offset);
                            outBuf.limit(info.offset + info.size);
                            ByteBuffer slice = outBuf.slice().order(ByteOrder.LITTLE_ENDIAN);
                            analyzer.observePcm(slice, channels, sampleRate, isFloat, info.presentationTimeUs);
                            updateScanProgress(job, progressBase, info.presentationTimeUs, durationUs);
                        }
                        codec.releaseOutputBuffer(outIdx, false);
                        if ((info.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                            outputEos = true;
                            break;
                        }
                    } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                        progressed = true;
                        MediaFormat outFmt = codec.getOutputFormat();
                        if (outFmt.containsKey(MediaFormat.KEY_SAMPLE_RATE)) {
                            sampleRate = outFmt.getInteger(MediaFormat.KEY_SAMPLE_RATE);
                        }
                        if (outFmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) {
                            channels = outFmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT);
                        }
                        if (outFmt.containsKey(MediaFormat.KEY_PCM_ENCODING)) {
                            isFloat = outFmt.getInteger(MediaFormat.KEY_PCM_ENCODING) == AudioFormat.ENCODING_PCM_FLOAT;
                        }
                    } else {
                        break;
                    }
                }

                if (progressed) {
                    idleLoops = 0;
                } else if (++idleLoops > 1000) {
                    job.error = "codec stalled";
                    return null;
                }
            }

            return job.cancelled.get() ? null : analyzer.finish();
        } finally {
            if (codec != null) {
                try { codec.stop(); } catch (Throwable ignored) {}
                try { codec.release(); } catch (Throwable ignored) {}
            }
            try { extractor.release(); } catch (Throwable ignored) {}
        }
    }

    private static void updateScanProgress(Job job, float base, long ptsUs, long durationUs) {
        if (durationUs > 0L && ptsUs >= 0L) {
            float frac = Math.min(1f, (float) ptsUs / (float) durationUs);
            job.progress = base + frac * (0.98f - base);
        }
    }

    private static byte[] readValidScoreFile(File file) {
        if (file == null || !file.isFile()) return null;
        long len = file.length();
        if (len < MusicScoreAnalyzer.HEADER_BYTES || len > 4L * 1024L * 1024L) return null;
        byte[] data = new byte[(int) len];
        try (FileInputStream in = new FileInputStream(file)) {
            int off = 0;
            while (off < data.length) {
                int r = in.read(data, off, data.length - off);
                if (r <= 0) return null;
                off += r;
            }
        } catch (IOException ex) {
            return null;
        }
        ByteBuffer hdr = ByteBuffer.wrap(data, 0, MusicScoreAnalyzer.HEADER_BYTES).order(ByteOrder.LITTLE_ENDIAN);
        int magic = hdr.getInt();
        int ver = hdr.getShort() & 0xFFFF;
        if (magic != MusicScoreAnalyzer.MAGIC || ver != MusicScoreAnalyzer.VERSION) {
            file.delete();
            return null;
        }
        return data;
    }

    private static void writeScoreFile(File dst, byte[] data) {
        File tmp = new File(dst.getParentFile(), dst.getName() + ".tmp");
        try (FileOutputStream out = new FileOutputStream(tmp)) {
            out.write(data);
            out.flush();
        } catch (IOException ex) {
            tmp.delete();
            return;
        }
        if (dst.exists()) dst.delete();
        if (!tmp.renameTo(dst)) tmp.delete();
    }

    private static void pruneCacheDir(File dir, long maxBytes, String keepPath) {
        File[] files = dir.listFiles();
        if (files == null || files.length == 0) return;
        long total = 0L;
        for (File f : files) {
            if (f.isFile()) total += f.length();
        }
        if (total <= maxBytes) return;
        Arrays.sort(files, Comparator.comparingLong(File::lastModified));
        String active = activePlaybackPath;
        for (File f : files) {
            if (total <= maxBytes) break;
            if (!f.isFile()) continue;
            String p = f.getAbsolutePath();
            if (p.equals(keepPath) || p.equals(active)) continue;
            long sz = f.length();
            if (f.delete()) total -= sz;
        }
    }

    private static String inferExtension(String contentType, String url) {
        String ct = contentType != null ? contentType.toLowerCase(Locale.ROOT) : "";
        if (ct.contains("flac")) return ".flac";
        if (ct.contains("mpeg") || ct.contains("mp3")) return ".mp3";
        if (ct.contains("mp4") || ct.contains("aac") || ct.contains("m4a")) return ".m4a";
        if (ct.contains("ogg") || ct.contains("vorbis")) return ".ogg";
        if (ct.contains("opus")) return ".opus";
        if (ct.contains("wav") || ct.contains("wave")) return ".wav";
        if (ct.contains("webm")) return ".webm";

        String u = url != null ? url.toLowerCase(Locale.ROOT) : "";
        int q = u.indexOf('?');
        if (q >= 0) u = u.substring(0, q);
        for (String ext : new String[] { ".flac", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".webm", ".mp4" }) {
            if (u.endsWith(ext)) return ext;
        }
        return ".audio";
    }

    private static String sha256Hex(String input) {
        try {
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            byte[] dig = md.digest(input.getBytes(StandardCharsets.UTF_8));
            StringBuilder sb = new StringBuilder(dig.length * 2);
            for (byte b : dig) {
                sb.append(Character.forDigit((b >>> 4) & 0xF, 16));
                sb.append(Character.forDigit(b & 0xF, 16));
            }
            return sb.toString();
        } catch (Exception ex) {
            return Integer.toHexString(input.hashCode());
        }
    }
}
