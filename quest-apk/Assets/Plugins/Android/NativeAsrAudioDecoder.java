package com.abplayer.xr;

import android.content.Context;
import android.media.AudioFormat;
import android.media.MediaCodec;
import android.media.MediaDataSource;
import android.media.MediaExtractor;
import android.media.MediaFormat;
import android.net.Uri;
import java.io.IOException;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URI;
import java.net.URL;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;

/**
 * Independent lookahead audio decoder (16 kHz mono PCM16) for offline ASR on PICO Space Pro.
 *
 * Completely decoupled from ExoPlayer, VideoOutput.java, and SpatialDsp.java.
 * Features:
 *  - Origin-scoped sensitive HTTP header filtering matching PlayerAPI / DualSubtitleRules
 *  - Leak-free MediaCodec lifecycle (assigned before configure/start, released before any wait)
 *  - Continuous resampling with overflow carry so decoded PCM is never dropped when chunk buffer fills
 *  - Instant cancellation polling on every codec dequeue iteration
 */
final class NativeAsrAudioDecoder {
    static final int TARGET_SAMPLE_RATE = 16000;
    private static final long DEQUEUE_TIMEOUT_US = 5_000L;
    private static final int MAX_IDLE_LOOPS = 400;
    private static final int MAX_OVERFLOW_SAMPLES = TARGET_SAMPLE_RATE * 2; // 2s bounded carry (64 KB)

    interface CancelProbe {
        boolean isCancelled();
    }

    interface SourceDecoder extends AutoCloseable {
        void open(Context context, String sourceUrl, Map<String, String> headers) throws IOException;
        default void openScoped(Context context, String sourceUrl, Map<String, String> rawHeaders,
                                String headerScopeOrigin, boolean strictOriginHeaders) throws IOException {
            Map<String, String> filtered = filterHeadersForUrl(
                sourceUrl, headerScopeOrigin, strictOriginHeaders, rawHeaders);
            open(context, sourceUrl, filtered);
        }
        void seekToMs(long positionMs) throws IOException;
        /**
         * Decodes up to targetEndMs (or until buffer full / EOS / cancelled).
         * Returns number of 16kHz mono PCM16 samples written into dst16kMono, or -1 on EOS.
         * Writes [chunkStartMs, chunkEndMs] into outTimeBoundsMs.
         */
        int decodeWindowChunk(short[] dst16kMono, int maxSamples, long targetEndMs,
                              long[] outTimeBoundsMs, CancelProbe cancelProbe) throws IOException;
        @Override void close();
    }

    interface DecoderFactory {
        SourceDecoder create();
    }

    static final class UnsupportedSourceException extends IOException {
        private static final long serialVersionUID = 1L;
        UnsupportedSourceException(String message) { super(message); }
    }

    private NativeAsrAudioDecoder() {}

    static boolean isAdaptiveManifestUrl(String url) {
        if (url == null) return false;
        String lower = url.trim().toLowerCase(Locale.ROOT);
        int q = lower.indexOf('?');
        if (q >= 0) lower = lower.substring(0, q);
        return lower.endsWith(".m3u8") || lower.endsWith(".mpd");
    }

    static boolean isSensitiveAuthHeader(String headerName) {
        if (headerName == null) return false;
        String t = headerName.trim().toLowerCase(Locale.ROOT);
        return "authorization".equals(t)
            || "cookie".equals(t)
            || "proxy-authorization".equals(t)
            || "x-access-token".equals(t)
            || "x-api-key".equals(t)
            || "x-emby-token".equals(t)
            || "x-mediabrowser-token".equals(t)
            || "x-plex-token".equals(t);
    }

    static boolean containsSensitiveAuthHeader(Map<String, String> headers) {
        if (headers == null || headers.isEmpty()) return false;
        for (Map.Entry<String, String> e : headers.entrySet()) {
            if (isSensitiveAuthHeader(e.getKey()) && e.getValue() != null && !e.getValue().trim().isEmpty()) {
                return true;
            }
        }
        return false;
    }

    static boolean isSameHttpOrigin(String urlA, String urlB) {
        if (urlA == null || urlB == null || urlA.trim().isEmpty() || urlB.trim().isEmpty()) return false;
        try {
            URI a = URI.create(urlA.trim());
            URI b = URI.create(urlB.trim());
            String sa = a.getScheme() != null ? a.getScheme().toLowerCase(Locale.ROOT) : "";
            String sb = b.getScheme() != null ? b.getScheme().toLowerCase(Locale.ROOT) : "";
            if (!("http".equals(sa) || "https".equals(sa)) || !sa.equals(sb)) return false;
            String ha = a.getHost() != null ? a.getHost().toLowerCase(Locale.ROOT) : "";
            String hb = b.getHost() != null ? b.getHost().toLowerCase(Locale.ROOT) : "";
            if (ha.isEmpty() || !ha.equals(hb)) return false;
            int pa = a.getPort() > 0 ? a.getPort() : ("https".equals(sa) ? 443 : 80);
            int pb = b.getPort() > 0 ? b.getPort() : ("https".equals(sb) ? 443 : 80);
            return pa == pb;
        } catch (Throwable ignored) {
            return false;
        }
    }

    /**
     * Filters HTTP headers enforcing full PlayerAPI / ExternalLaunchParser origin isolation:
     * - Sanitizes forbidden headers (Host/Range/control chars).
     * - Any sensitive auth header automatically activates strict origin scoping.
     * - Under strict origin scoping, BOTH sensitive auth headers AND non-safe custom headers
     *   (e.g. X-Session-Token) are stripped on cross-origin targets, leaving only safe media headers.
     */
    static Map<String, String> filterHeadersForUrl(
            String targetUrl,
            String authorizedOriginUrl,
            boolean strictOriginHeaders,
            Map<String, String> rawHeaders) {
        if (rawHeaders == null || rawHeaders.isEmpty()) return Collections.emptyMap();
        Map<String, String> sanitized = ExternalLaunchParser.sanitizeHeaders(rawHeaders);
        if (sanitized.isEmpty()) return Collections.emptyMap();
        boolean hasSensitive = ExternalLaunchParser.containsSensitiveAuthHeader(sanitized)
            || containsSensitiveAuthHeader(sanitized);
        boolean effectiveStrict = strictOriginHeaders || hasSensitive;
        String allowedOrigin = (authorizedOriginUrl != null && !authorizedOriginUrl.trim().isEmpty())
            ? ExternalLaunchParser.extractOrigin(authorizedOriginUrl)
            : ExternalLaunchParser.extractOrigin(targetUrl);
        boolean sameOrigin = !allowedOrigin.isEmpty() && isSameHttpOrigin(targetUrl, allowedOrigin);

        Map<String, String> filtered = new LinkedHashMap<>();
        for (Map.Entry<String, String> e : sanitized.entrySet()) {
            String k = e.getKey();
            String v = e.getValue();
            if (k == null || k.isEmpty() || v == null) continue;
            if (!ExternalLaunchParser.isHeaderAllowedForTarget(k, effectiveStrict, allowedOrigin, targetUrl)) {
                continue;
            }
            if (!sameOrigin && (isSensitiveAuthHeader(k)
                    || (effectiveStrict && !ExternalLaunchParser.isSafeCrossOriginMediaHeader(k)))) {
                continue;
            }
            filtered.put(k, v);
        }
        return filtered;
    }

    /**
     * Fail-closed header filter: retains ONLY safe cross-origin media headers (User-Agent/Referer/Origin/Accept/Accept-Language)
     * and never passes any auth or custom headers regardless of target URL (P1-C).
     */
    static Map<String, String> safeMediaHeadersOnly(Map<String, String> rawHeaders) {
        if (rawHeaders == null || rawHeaders.isEmpty()) return Collections.emptyMap();
        Map<String, String> sanitized = ExternalLaunchParser.sanitizeHeaders(rawHeaders);
        Map<String, String> safe = new LinkedHashMap<>();
        for (Map.Entry<String, String> e : sanitized.entrySet()) {
            String k = e.getKey();
            String v = e.getValue();
            if (k != null && !k.isEmpty() && v != null
                    && !isSensitiveAuthHeader(k)
                    && ExternalLaunchParser.isSafeCrossOriginMediaHeader(k)) {
                safe.put(k, v);
            }
        }
        return safe;
    }

    static final class ResolvedHttpTarget {
        final String url;
        final Map<String, String> headers;
        final int redirectsFollowed;

        ResolvedHttpTarget(String url, Map<String, String> headers, int redirectsFollowed) {
            this.url = url;
            this.headers = headers;
            this.redirectsFollowed = redirectsFollowed;
        }
    }

    /**
     * Resolves HTTP redirects hop-by-hop (up to 5 hops) with strict per-hop origin header scoping
     * whenever sensitive auth headers are present, so MediaExtractor never forwards credentials
     * across cross-origin redirects (P1-13 parity with PlayerAPI.java).
     */
    static ResolvedHttpTarget resolveHttpRedirectsWithScopedHeaders(
            String initialUrl,
            String authorizedOriginUrl,
            boolean strictOriginHeaders,
            Map<String, String> rawHeaders) {
        if (initialUrl == null) return new ResolvedHttpTarget("", Collections.emptyMap(), 0);
        String cleanUrl = initialUrl.trim();
        boolean hasSensitive = containsSensitiveAuthHeader(rawHeaders);
        boolean effectiveStrict = strictOriginHeaders || hasSensitive;
        String allowedOrigin = (authorizedOriginUrl != null && !authorizedOriginUrl.trim().isEmpty())
            ? authorizedOriginUrl.trim() : cleanUrl;
        Map<String, String> currentHeaders = filterHeadersForUrl(cleanUrl, allowedOrigin, effectiveStrict, rawHeaders);

        boolean isHttp = cleanUrl.startsWith("http://") || cleanUrl.startsWith("https://");
        if (!isHttp || !effectiveStrict) {
            return new ResolvedHttpTarget(cleanUrl, currentHeaders, 0);
        }

        String currentUrl = cleanUrl;
        int hops = 0;
        final int maxHops = 5;
        for (int hop = 0; hop < maxHops; hop++) {
            Map<String, String> hopHeaders = filterHeadersForUrl(currentUrl, allowedOrigin, effectiveStrict, rawHeaders);
            HttpURLConnection conn = null;
            try {
                conn = (HttpURLConnection) new URL(currentUrl).openConnection();
                conn.setInstanceFollowRedirects(false);
                conn.setConnectTimeout(3000);
                conn.setReadTimeout(3000);
                conn.setRequestMethod("HEAD");
                for (Map.Entry<String, String> h : hopHeaders.entrySet()) {
                    conn.setRequestProperty(h.getKey(), h.getValue());
                }
                int code = conn.getResponseCode();
                if (code == 405 || code == 501) {
                    conn.disconnect();
                    conn = (HttpURLConnection) new URL(currentUrl).openConnection();
                    conn.setInstanceFollowRedirects(false);
                    conn.setConnectTimeout(3000);
                    conn.setReadTimeout(3000);
                    conn.setRequestMethod("GET");
                    conn.setRequestProperty("Range", "bytes=0-0");
                    for (Map.Entry<String, String> h : hopHeaders.entrySet()) {
                        conn.setRequestProperty(h.getKey(), h.getValue());
                    }
                    code = conn.getResponseCode();
                }
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308) {
                    String loc = conn.getHeaderField("Location");
                    if (loc == null || loc.trim().isEmpty()) {
                        return new ResolvedHttpTarget(currentUrl, hopHeaders, hops);
                    }
                    URI nextUri = URI.create(currentUrl).resolve(loc.trim());
                    String nextUrl = nextUri.toString();
                    if (!(nextUrl.startsWith("http://") || nextUrl.startsWith("https://"))) {
                        return new ResolvedHttpTarget(currentUrl, hopHeaders, hops);
                    }
                    currentUrl = nextUrl;
                    hops++;
                    currentHeaders = filterHeadersForUrl(currentUrl, allowedOrigin, effectiveStrict, rawHeaders);
                    continue;
                }
                return new ResolvedHttpTarget(currentUrl, hopHeaders, hops);
            } catch (Throwable ignored) {
                // Fail-closed: strip all sensitive & non-safe custom headers if redirect check could not verify final target.
                return new ResolvedHttpTarget(currentUrl, safeMediaHeadersOnly(rawHeaders), hops);
            } finally {
                if (conn != null) {
                    try { conn.disconnect(); } catch (Throwable ignored) {}
                }
            }
        }
        // Exceeded max redirect hops: fail-closed to safe media headers only before handing to MediaExtractor.
        return new ResolvedHttpTarget(currentUrl, safeMediaHeadersOnly(rawHeaders), hops);
    }

    static SourceDecoder createDefaultDecoder() {
        return new MediaCodecSourceDecoder();
    }

    /**
     * Pure-Java origin-scoped HTTP Range reader enforcing hop-by-hop redirect resolution with
     * per-hop sensitive header filtering on EVERY actual GET/Range request so Android's
     * MediaHTTPConnection never forwards auth credentials across dynamic cross-origin redirects.
     */
    static final class ScopedHttpRangeReader implements java.io.Closeable {
        private static final int READ_AHEAD_BYTES = 65536;
        private static final long MAX_NON_RANGE_SKIP_BYTES = 256L * 1024L;
        private static final int MAX_REDIRECTS = 5;
        private static final int CONNECT_TIMEOUT_MS = 5000;
        private static final int READ_TIMEOUT_MS = 8000;

        private final String initialUrl;
        private final String allowedOrigin;
        private final boolean strictOriginHeaders;
        private final Map<String, String> rawHeaders;

        private String activeUrl;
        private long totalSize = -1L;
        private byte[] cacheBuf = new byte[0];
        private long cacheStart = -1L;
        private int cacheLen = 0;
        private boolean rangeUnsupported = false;
        private HttpURLConnection seqConn;
        private InputStream seqStream;
        private long seqPos = -1L;
        private volatile boolean closed = false;
        private volatile HttpURLConnection inFlightConn;

        ScopedHttpRangeReader(
                String initialUrl,
                String authorizedOriginUrl,
                boolean strictOriginHeaders,
                Map<String, String> rawHeaders) {
            this.initialUrl = initialUrl != null ? initialUrl.trim() : "";
            this.activeUrl = this.initialUrl;
            this.strictOriginHeaders = strictOriginHeaders || containsSensitiveAuthHeader(rawHeaders);
            this.allowedOrigin = (authorizedOriginUrl != null && !authorizedOriginUrl.trim().isEmpty())
                ? authorizedOriginUrl.trim() : this.initialUrl;
            this.rawHeaders = rawHeaders != null
                ? new LinkedHashMap<>(rawHeaders)
                : Collections.emptyMap();
        }

        public synchronized long getSize() throws IOException {
            if (closed) throw new IOException("data source closed");
            if (totalSize >= 0L) return totalSize;
            byte[] probe = new byte[1];
            readAt(0L, probe, 0, 1);
            return totalSize;
        }

        public synchronized int readAt(long position, byte[] buffer, int offset, int size) throws IOException {
            if (closed) throw new IOException("data source closed");
            if (position < 0L || size <= 0) return 0;
            if (totalSize >= 0L && position >= totalSize) return -1;

            if (cacheLen > 0 && position >= cacheStart && position < cacheStart + cacheLen) {
                int rel = (int) (position - cacheStart);
                int avail = Math.min(size, cacheLen - rel);
                System.arraycopy(cacheBuf, rel, buffer, offset, avail);
                return avail;
            }

            int fetchSize = Math.max(size, READ_AHEAD_BYTES);
            long rangeEnd = position + fetchSize - 1L;
            if (totalSize > 0L && rangeEnd >= totalSize) {
                rangeEnd = totalSize - 1L;
            }

            // Reuse open sequential HTTP 200 stream when server ignores Range requests, avoiding O(N^2) re-downloads.
            if (rangeUnsupported) {
                if (seqStream != null && position >= seqPos && (position - seqPos) <= MAX_NON_RANGE_SKIP_BYTES) {
                    long skip = position - seqPos;
                    if (skip > 0L && !skipFully(seqStream, skip)) {
                        closeSeqStreamLocked();
                        return -1;
                    }
                    seqPos = position;
                    int targetRead = (int) Math.min((long) fetchSize,
                        totalSize > 0L ? Math.max(0L, totalSize - position) : (long) fetchSize);
                    if (targetRead <= 0) return -1;
                    int got = readIntoCacheOrBufferLocked(seqStream, position, buffer, offset, size, targetRead);
                    if (got > 0) {
                        seqPos = position + (size <= READ_AHEAD_BYTES ? cacheLen : got);
                    } else {
                        closeSeqStreamLocked();
                    }
                    return got;
                }
                if (position > MAX_NON_RANGE_SKIP_BYTES) {
                    closeSeqStreamLocked();
                    throw new UnsupportedSourceException(
                        "HTTP source does not support byte-range seeking for scoped ASR at offset " + position);
                }
                closeSeqStreamLocked();
            }

            HttpURLConnection conn = openScopedRangeConnection(activeUrl, position, rangeEnd, true);
            if (conn == null) return -1;
            boolean keepConnForSeq = false;
            try {
                int code = conn.getResponseCode();
                if (code == 416) {
                    parseContentRangeTotal(conn.getHeaderField("Content-Range"));
                    return -1;
                }
                if (code != 206 && code != 200) {
                    throw new IOException("HTTP " + code + " reading audio range");
                }

                long bodyStartOffset = 0L;
                if (code == 206) {
                    rangeUnsupported = false;
                    String cr = conn.getHeaderField("Content-Range");
                    parseContentRangeTotal(cr);
                    long actualStart = parseContentRangeStart(cr);
                    if (actualStart >= 0L && actualStart < position) {
                        bodyStartOffset = position - actualStart;
                    } else if (actualStart > position) {
                        throw new IOException("Unexpected Content-Range start " + actualStart + " for " + position);
                    }
                } else {
                    rangeUnsupported = true;
                    long cl = conn.getContentLengthLong();
                    if (cl >= 0L) totalSize = cl;
                    if (position > MAX_NON_RANGE_SKIP_BYTES) {
                        throw new UnsupportedSourceException(
                            "HTTP source ignored Range header at offset " + position);
                    }
                    bodyStartOffset = position;
                }

                InputStream is = conn.getInputStream();
                if (bodyStartOffset > 0L) {
                    if (!skipFully(is, bodyStartOffset)) return -1;
                }

                int targetRead = (int) Math.min((long) fetchSize,
                    totalSize > 0L ? Math.max(0L, totalSize - position) : (long) fetchSize);
                if (targetRead <= 0) return -1;

                int got = readIntoCacheOrBufferLocked(is, position, buffer, offset, size, targetRead);
                if (code == 200 && got > 0 && !closed) {
                    int advanced = size <= READ_AHEAD_BYTES ? cacheLen : got;
                    if (totalSize < 0L || position + advanced < totalSize) {
                        seqConn = conn;
                        seqStream = is;
                        seqPos = position + advanced;
                        keepConnForSeq = true;
                    }
                }
                return got;
            } finally {
                inFlightConn = null;
                if (!keepConnForSeq) {
                    try { conn.disconnect(); } catch (Throwable ignored) {}
                }
            }
        }

        private boolean skipFully(InputStream is, long toSkip) throws IOException {
            byte[] skipBuf = new byte[4096];
            while (toSkip > 0L && !closed) {
                int n = is.read(skipBuf, 0, (int) Math.min(skipBuf.length, toSkip));
                if (n < 0) return false;
                toSkip -= n;
            }
            if (closed) throw new IOException("data source closed");
            return true;
        }

        private int readIntoCacheOrBufferLocked(
                InputStream is, long position, byte[] buffer, int offset, int size, int targetRead) throws IOException {
            if (size <= READ_AHEAD_BYTES) {
                if (cacheBuf.length < targetRead) cacheBuf = new byte[targetRead];
                int got = readFullyUpTo(is, cacheBuf, 0, targetRead);
                if (got <= 0) {
                    cacheStart = -1L;
                    cacheLen = 0;
                    return -1;
                }
                cacheStart = position;
                cacheLen = got;
                int copy = Math.min(size, got);
                System.arraycopy(cacheBuf, 0, buffer, offset, copy);
                return copy;
            } else {
                int got = readFullyUpTo(is, buffer, offset, size);
                return got <= 0 ? -1 : got;
            }
        }

        private void closeSeqStreamLocked() {
            InputStream s = seqStream;
            seqStream = null;
            HttpURLConnection c = seqConn;
            seqConn = null;
            seqPos = -1L;
            if (s != null) {
                try { s.close(); } catch (Throwable ignored) {}
            }
            if (c != null) {
                try { c.disconnect(); } catch (Throwable ignored) {}
            }
        }

        private HttpURLConnection openScopedRangeConnection(
                String startUrl, long rangeStart, long rangeEnd, boolean allowResetToInitial) throws IOException {
            String curUrl = startUrl;
            for (int hop = 0; hop <= MAX_REDIRECTS; hop++) {
                if (closed) throw new IOException("data source closed");
                if (!(curUrl.startsWith("http://") || curUrl.startsWith("https://"))) {
                    throw new IOException("Non-HTTP URL blocked in scoped audio source");
                }
                Map<String, String> hopHeaders = filterHeadersForUrl(
                    curUrl, allowedOrigin, strictOriginHeaders, rawHeaders);
                HttpURLConnection conn = (HttpURLConnection) new URL(curUrl).openConnection();
                inFlightConn = conn;
                conn.setInstanceFollowRedirects(false);
                conn.setConnectTimeout(CONNECT_TIMEOUT_MS);
                conn.setReadTimeout(READ_TIMEOUT_MS);
                conn.setRequestMethod("GET");
                conn.setRequestProperty("Accept-Encoding", "identity");
                conn.setRequestProperty("Range", "bytes=" + rangeStart + "-" + rangeEnd);
                for (Map.Entry<String, String> h : hopHeaders.entrySet()) {
                    conn.setRequestProperty(h.getKey(), h.getValue());
                }
                int code;
                try {
                    code = conn.getResponseCode();
                } catch (IOException ex) {
                    inFlightConn = null;
                    try { conn.disconnect(); } catch (Throwable ignored) {}
                    throw ex;
                }
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308) {
                    String loc = conn.getHeaderField("Location");
                    inFlightConn = null;
                    try { conn.disconnect(); } catch (Throwable ignored) {}
                    if (loc == null || loc.trim().isEmpty()) {
                        throw new IOException("Redirect without Location header");
                    }
                    if (hop == MAX_REDIRECTS) {
                        throw new IOException("Too many HTTP redirects in scoped audio source");
                    }
                    URI nextUri = URI.create(curUrl).resolve(loc.trim());
                    String nextUrl = nextUri.toString();
                    if (!(nextUrl.startsWith("http://") || nextUrl.startsWith("https://"))) {
                        throw new IOException("Redirect to non-HTTP scheme blocked");
                    }
                    curUrl = nextUrl;
                    continue;
                }
                if ((code == 403 || code == 410) && allowResetToInitial && !curUrl.equals(initialUrl)) {
                    inFlightConn = null;
                    try { conn.disconnect(); } catch (Throwable ignored) {}
                    activeUrl = initialUrl;
                    return openScopedRangeConnection(initialUrl, rangeStart, rangeEnd, false);
                }
                activeUrl = curUrl;
                return conn;
            }
            throw new IOException("Exceeded max redirects");
        }

        private int readFullyUpTo(InputStream is, byte[] dst, int off, int maxLen) throws IOException {
            int total = 0;
            while (total < maxLen && !closed) {
                int n = is.read(dst, off + total, maxLen - total);
                if (n < 0) break;
                total += n;
            }
            if (closed) throw new IOException("data source closed");
            return total;
        }

        private void parseContentRangeTotal(String contentRange) {
            if (contentRange == null) return;
            int slash = contentRange.lastIndexOf('/');
            if (slash < 0 || slash + 1 >= contentRange.length()) return;
            String tail = contentRange.substring(slash + 1).trim();
            if ("*".equals(tail)) return;
            try {
                long parsed = Long.parseLong(tail);
                if (parsed >= 0L) totalSize = parsed;
            } catch (NumberFormatException ignored) {}
        }

        private static long parseContentRangeStart(String contentRange) {
            if (contentRange == null) return -1L;
            String s = contentRange.trim();
            if (!s.toLowerCase(Locale.ROOT).startsWith("bytes ")) return -1L;
            int dash = s.indexOf('-', 6);
            if (dash <= 6) return -1L;
            try {
                return Long.parseLong(s.substring(6, dash).trim());
            } catch (NumberFormatException ignored) {
                return -1L;
            }
        }

        @Override
        public void close() {
            closed = true;
            HttpURLConnection c = inFlightConn;
            inFlightConn = null;
            if (c != null) {
                try { c.disconnect(); } catch (Throwable ignored) {}
            }
            HttpURLConnection sc = seqConn;
            if (sc != null) {
                try { sc.disconnect(); } catch (Throwable ignored) {}
            }
            synchronized (this) {
                closeSeqStreamLocked();
                cacheBuf = new byte[0];
                cacheStart = -1L;
                cacheLen = 0;
            }
        }
    }

    /** Thin Android {@link MediaDataSource} adapter over {@link ScopedHttpRangeReader}. */
    static final class ScopedHttpMediaDataSource extends MediaDataSource {
        private final ScopedHttpRangeReader reader;

        ScopedHttpMediaDataSource(
                String initialUrl,
                String authorizedOriginUrl,
                boolean strictOriginHeaders,
                Map<String, String> rawHeaders) {
            this.reader = new ScopedHttpRangeReader(initialUrl, authorizedOriginUrl, strictOriginHeaders, rawHeaders);
        }

        @Override
        public long getSize() throws IOException {
            return reader.getSize();
        }

        @Override
        public int readAt(long position, byte[] buffer, int offset, int size) throws IOException {
            return reader.readAt(position, buffer, offset, size);
        }

        @Override
        public void close() {
            reader.close();
        }
    }

    /**
     * Downmixes interleaved PCM16/PCMFloat bytes to 16 kHz mono PCM16 using linear interpolation
     * with continuous phase preservation. Writes any samples exceeding dstCapacity into overflowOut
     * (if provided) so audio frames are never silently dropped across chunk boundaries.
     */
    static int resampleInterleavedTo16kMono(
            ByteBuffer pcmBytes,
            int channels,
            int sourceSampleRate,
            boolean isFloat,
            short[] dst,
            int dstOffset,
            int dstCapacity) {
        return resampleWithOverflow(pcmBytes, channels, sourceSampleRate, isFloat,
            dst, dstOffset, dstCapacity, null, null, null);
    }

    static int resampleWithOverflow(
            ByteBuffer pcmBytes,
            int channels,
            int sourceSampleRate,
            boolean isFloat,
            short[] dst,
            int dstOffset,
            int dstCapacity,
            double[] ioPhase,
            short[] overflowDst,
            int[] ioOverflowCount) {
        if (pcmBytes == null || dst == null || dstCapacity <= dstOffset) return 0;
        int safeCh = Math.max(1, channels);
        int safeRate = Math.max(8000, sourceSampleRate);
        int bytesPerSample = isFloat ? 4 : 2;
        int frameStride = safeCh * bytesPerSample;
        int remaining = pcmBytes.remaining();
        int srcFrames = remaining / frameStride;
        if (srcFrames <= 0) return 0;

        int basePos = pcmBytes.position();
        int dstAvail = dstCapacity - dstOffset;
        int written = 0;

        if (safeRate == TARGET_SAMPLE_RATE) {
            for (int i = 0; i < srcFrames; i++) {
                short sample = floatToPcm16(readMonoFrame(pcmBytes, basePos + i * frameStride, safeCh, isFloat));
                if (written < dstAvail) {
                    dst[dstOffset + written++] = sample;
                } else if (overflowDst != null && ioOverflowCount != null && ioOverflowCount[0] < overflowDst.length) {
                    overflowDst[ioOverflowCount[0]++] = sample;
                }
            }
            if (ioPhase != null && ioPhase.length > 0) ioPhase[0] = 0.0;
            return written;
        }

        double ratio = (double) safeRate / (double) TARGET_SAMPLE_RATE;
        double srcPos = (ioPhase != null && ioPhase.length > 0) ? Math.max(0.0, ioPhase[0]) : 0.0;
        while (srcPos < srcFrames) {
            int idx0 = (int) srcPos;
            int idx1 = Math.min(srcFrames - 1, idx0 + 1);
            float frac = (float) (srcPos - idx0);
            float v0 = readMonoFrame(pcmBytes, basePos + idx0 * frameStride, safeCh, isFloat);
            float v1 = readMonoFrame(pcmBytes, basePos + idx1 * frameStride, safeCh, isFloat);
            short sample = floatToPcm16(v0 + (v1 - v0) * frac);
            if (written < dstAvail) {
                dst[dstOffset + written++] = sample;
            } else if (overflowDst != null && ioOverflowCount != null && ioOverflowCount[0] < overflowDst.length) {
                overflowDst[ioOverflowCount[0]++] = sample;
            }
            srcPos += ratio;
        }
        if (ioPhase != null && ioPhase.length > 0) {
            ioPhase[0] = Math.max(0.0, srcPos - srcFrames);
        }
        return written;
    }

    private static float readMonoFrame(ByteBuffer buf, int byteOffset, int channels, boolean isFloat) {
        float sum = 0f;
        if (isFloat) {
            for (int c = 0; c < channels; c++) {
                sum += buf.getFloat(byteOffset + c * 4);
            }
        } else {
            for (int c = 0; c < channels; c++) {
                sum += buf.getShort(byteOffset + c * 2) / 32768.0f;
            }
        }
        return sum / (float) channels;
    }

    private static short floatToPcm16(float v) {
        if (Float.isNaN(v)) return 0;
        if (v >= 1.0f) return Short.MAX_VALUE;
        if (v <= -1.0f) return Short.MIN_VALUE;
        return (short) Math.round(v * 32767.0f);
    }

    private static final class MediaCodecSourceDecoder implements SourceDecoder {
        private MediaExtractor extractor;
        private ScopedHttpMediaDataSource scopedHttpSource;
        private MediaCodec codec;
        private MediaFormat audioFormat;
        private String mime = "";
        private int sampleRate = 48000;
        private int channels = 2;
        private boolean isFloat = false;
        private boolean rawPcmMode = false;
        private boolean inputEos = false;
        private boolean outputEos = false;
        private long lastDecodedPtsMs = -1L;
        private ByteBuffer rawScratch;
        private final double[] resamplePhase = new double[] { 0.0 };
        private final short[] overflowBuf = new short[MAX_OVERFLOW_SAMPLES];
        private final int[] overflowCount = new int[] { 0 };
        private long overflowStartMs = 0L;
        private final MediaCodec.BufferInfo bufferInfo = new MediaCodec.BufferInfo();

        @Override
        public void openScoped(Context context, String sourceUrl, Map<String, String> rawHeaders,
                               String headerScopeOrigin, boolean strictOriginHeaders) throws IOException {
            String cleanUrl = sourceUrl != null ? sourceUrl.trim() : "";
            boolean isHttp = cleanUrl.startsWith("http://") || cleanUrl.startsWith("https://");
            Map<String, String> sanitized = rawHeaders != null
                ? ExternalLaunchParser.sanitizeHeaders(rawHeaders)
                : Collections.emptyMap();
            boolean hasSensitive = containsSensitiveAuthHeader(sanitized)
                || ExternalLaunchParser.containsSensitiveAuthHeader(sanitized);
            boolean effectiveStrict = strictOriginHeaders || hasSensitive;
            if (isHttp && effectiveStrict) {
                openWithScopedHttpDataSource(cleanUrl, headerScopeOrigin, true, sanitized);
                return;
            }
            ResolvedHttpTarget resolved = resolveHttpRedirectsWithScopedHeaders(
                cleanUrl, headerScopeOrigin, false, sanitized);
            open(context, resolved.url, resolved.headers);
        }

        private void openWithScopedHttpDataSource(
                String cleanUrl,
                String headerScopeOrigin,
                boolean strictOriginHeaders,
                Map<String, String> rawHeaders) throws IOException {
            close();
            if (cleanUrl.isEmpty()) throw new IOException("empty audio source URL");
            if (isAdaptiveManifestUrl(cleanUrl)) {
                throw new UnsupportedSourceException("adaptive HLS/DASH manifest requires resolved audio stream");
            }
            ScopedHttpMediaDataSource dataSource = new ScopedHttpMediaDataSource(
                cleanUrl, headerScopeOrigin, strictOriginHeaders, rawHeaders);
            MediaExtractor ext = new MediaExtractor();
            boolean ok = false;
            try {
                ext.setDataSource(dataSource);
                initFromExtractor(ext, dataSource);
                ok = true;
            } finally {
                if (!ok) {
                    if (this.extractor == null) {
                        try { ext.release(); } catch (Throwable ignored) {}
                    }
                    if (this.scopedHttpSource == null) {
                        try { dataSource.close(); } catch (Throwable ignored) {}
                    }
                    close();
                }
            }
        }

        @Override
        public void open(Context context, String sourceUrl, Map<String, String> headers) throws IOException {
            close();
            if (sourceUrl == null || sourceUrl.trim().isEmpty()) {
                throw new IOException("empty audio source URL");
            }
            String cleanUrl = sourceUrl.trim();
            if (isAdaptiveManifestUrl(cleanUrl)) {
                throw new UnsupportedSourceException("adaptive HLS/DASH manifest requires resolved audio stream");
            }

            MediaExtractor ext = new MediaExtractor();
            boolean ok = false;
            try {
                if (cleanUrl.startsWith("content://")) {
                    if (context == null) throw new IOException("context required for content:// URI");
                    ext.setDataSource(context, Uri.parse(cleanUrl), headers);
                } else if (cleanUrl.startsWith("file://")) {
                    String path = Uri.parse(cleanUrl).getPath();
                    if (path == null || path.isEmpty()) throw new IOException("empty file URI");
                    ext.setDataSource(path);
                } else if (cleanUrl.startsWith("http://") || cleanUrl.startsWith("https://")) {
                    ext.setDataSource(cleanUrl, headers);
                } else {
                    ext.setDataSource(cleanUrl);
                }
                initFromExtractor(ext, null);
                ok = true;
            } finally {
                if (!ok) {
                    if (this.extractor == null) {
                        try { ext.release(); } catch (Throwable ignored) {}
                    }
                    close();
                }
            }
        }

        private void initFromExtractor(MediaExtractor ext, ScopedHttpMediaDataSource dataSource) throws IOException {
                int audioTrack = -1;
                MediaFormat foundFmt = null;
                String foundMime = "";
                int trackCount = ext.getTrackCount();
                for (int i = 0; i < trackCount; i++) {
                    MediaFormat f = ext.getTrackFormat(i);
                    String m = f.getString(MediaFormat.KEY_MIME);
                    if (m != null && m.startsWith("audio/")) {
                        audioTrack = i;
                        foundFmt = f;
                        foundMime = m;
                        break;
                    }
                }
                if (audioTrack < 0 || foundFmt == null) {
                    throw new IOException("no audio track found");
                }
                ext.selectTrack(audioTrack);

                this.extractor = ext;
                this.scopedHttpSource = dataSource;
                this.audioFormat = foundFmt;
                this.mime = foundMime;
                this.sampleRate = foundFmt.containsKey(MediaFormat.KEY_SAMPLE_RATE)
                    ? foundFmt.getInteger(MediaFormat.KEY_SAMPLE_RATE) : 48000;
                this.channels = foundFmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)
                    ? foundFmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT) : 2;
                int pcmEnc = foundFmt.containsKey(MediaFormat.KEY_PCM_ENCODING)
                    ? foundFmt.getInteger(MediaFormat.KEY_PCM_ENCODING)
                    : AudioFormat.ENCODING_PCM_16BIT;
                this.isFloat = pcmEnc == AudioFormat.ENCODING_PCM_FLOAT;
                this.rawPcmMode = "audio/raw".equals(foundMime)
                    && (pcmEnc == AudioFormat.ENCODING_PCM_16BIT || pcmEnc == AudioFormat.ENCODING_PCM_FLOAT);

                if (rawPcmMode) {
                    this.rawScratch = ByteBuffer.allocateDirect(65536).order(ByteOrder.LITTLE_ENDIAN);
                } else {
                    // Assign this.codec BEFORE configure()/start() so close() always releases it on any failure (P2-01).
                    MediaCodec dec = MediaCodec.createDecoderByType(foundMime);
                    this.codec = dec;
                    dec.configure(foundFmt, null, null, 0);
                    dec.start();
                }
                this.inputEos = false;
                this.outputEos = false;
                this.lastDecodedPtsMs = -1L;
                this.resamplePhase[0] = 0.0;
                this.overflowCount[0] = 0;
        }

        @Override
        public void seekToMs(long positionMs) throws IOException {
            if (extractor == null) throw new IOException("decoder not open");
            long targetUs = Math.max(0L, positionMs) * 1000L;
            extractor.seekTo(targetUs, MediaExtractor.SEEK_TO_PREVIOUS_SYNC);
            if (codec != null) {
                try {
                    codec.flush();
                } catch (IllegalStateException ex) {
                    MediaCodec old = codec;
                    codec = null;
                    try { old.stop(); } catch (Throwable ignored) {}
                    try { old.release(); } catch (Throwable ignored) {}
                    MediaCodec fresh = MediaCodec.createDecoderByType(mime);
                    codec = fresh;
                    fresh.configure(audioFormat, null, null, 0);
                    fresh.start();
                }
            }
            inputEos = false;
            outputEos = false;
            resamplePhase[0] = 0.0;
            overflowCount[0] = 0;
            lastDecodedPtsMs = Math.max(0L, positionMs);
        }

        @Override
        public int decodeWindowChunk(short[] dst16kMono, int maxSamples, long targetEndMs,
                                     long[] outTimeBoundsMs, CancelProbe cancelProbe) throws IOException {
            if (extractor == null) throw new IOException("decoder not open");
            int cap = Math.min(maxSamples, dst16kMono.length);
            if (cap <= 0) return 0;

            int written = 0;
            long firstPtsMs = -1L;
            long endPtsMs = lastDecodedPtsMs >= 0L ? lastDecodedPtsMs : 0L;

            // Drain any leftover resampled PCM from the previous chunk before decoding more (P2-03).
            if (overflowCount[0] > 0) {
                int take = Math.min(overflowCount[0], cap);
                System.arraycopy(overflowBuf, 0, dst16kMono, 0, take);
                firstPtsMs = overflowStartMs;
                written = take;
                endPtsMs = overflowStartMs + ((take * 1000L) / TARGET_SAMPLE_RATE);
                lastDecodedPtsMs = endPtsMs;
                int rem = overflowCount[0] - take;
                if (rem > 0) {
                    System.arraycopy(overflowBuf, take, overflowBuf, 0, rem);
                    overflowStartMs = endPtsMs;
                }
                overflowCount[0] = rem;
                if (written >= cap || (targetEndMs > 0L && endPtsMs >= targetEndMs)) {
                    fillBounds(outTimeBoundsMs, firstPtsMs, endPtsMs);
                    return written;
                }
            }

            if (outputEos) {
                if (written > 0) {
                    fillBounds(outTimeBoundsMs, firstPtsMs, endPtsMs);
                    return written;
                }
                return -1;
            }

            if (rawPcmMode) {
                while (written < cap) {
                    if (cancelProbe != null && cancelProbe.isCancelled()) break;
                    rawScratch.clear();
                    int read = extractor.readSampleData(rawScratch, 0);
                    if (read < 0) {
                        outputEos = true;
                        break;
                    }
                    long ptsMs = Math.max(0L, extractor.getSampleTime() / 1000L);
                    rawScratch.position(0).limit(read);
                    int beforeOv = overflowCount[0];
                    int n = resampleWithOverflow(rawScratch, channels, sampleRate, isFloat,
                        dst16kMono, written, cap, resamplePhase, overflowBuf, overflowCount);
                    if (n > 0) {
                        if (firstPtsMs < 0L) firstPtsMs = ptsMs;
                        written += n;
                        endPtsMs = ptsMs + ((n * 1000L) / TARGET_SAMPLE_RATE);
                        lastDecodedPtsMs = endPtsMs;
                        if (beforeOv == 0 && overflowCount[0] > 0) overflowStartMs = endPtsMs;
                    }
                    extractor.advance();
                    if (targetEndMs > 0L && endPtsMs >= targetEndMs) break;
                }
                fillBounds(outTimeBoundsMs, firstPtsMs, endPtsMs);
                return (written == 0 && outputEos) ? -1 : written;
            }

            if (codec == null) throw new IOException("codec not initialized");
            int idleLoops = 0;
            while (written < cap && !outputEos) {
                if (cancelProbe != null && cancelProbe.isCancelled()) break;
                boolean progressed = false;

                if (!inputEos) {
                    int inIdx = codec.dequeueInputBuffer(DEQUEUE_TIMEOUT_US);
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
                                long ptsUs = Math.max(0L, extractor.getSampleTime());
                                codec.queueInputBuffer(inIdx, 0, sampleSize, ptsUs, 0);
                                extractor.advance();
                            }
                        }
                    }
                }

                for (int drain = 0; drain < 6 && written < cap; drain++) {
                    if (cancelProbe != null && cancelProbe.isCancelled()) break;
                    int outIdx = codec.dequeueOutputBuffer(bufferInfo, drain == 0 ? DEQUEUE_TIMEOUT_US : 0L);
                    if (outIdx >= 0) {
                        progressed = true;
                        ByteBuffer outBuf = codec.getOutputBuffer(outIdx);
                        if (outBuf != null && bufferInfo.size > 0) {
                            outBuf.position(bufferInfo.offset);
                            outBuf.limit(bufferInfo.offset + bufferInfo.size);
                            ByteBuffer slice = outBuf.slice().order(ByteOrder.LITTLE_ENDIAN);
                            long ptsMs = Math.max(0L, bufferInfo.presentationTimeUs / 1000L);
                            int beforeOv = overflowCount[0];
                            int n = resampleWithOverflow(slice, channels, sampleRate, isFloat,
                                dst16kMono, written, cap, resamplePhase, overflowBuf, overflowCount);
                            if (n > 0) {
                                if (firstPtsMs < 0L) firstPtsMs = ptsMs;
                                written += n;
                                endPtsMs = ptsMs + ((n * 1000L) / TARGET_SAMPLE_RATE);
                                lastDecodedPtsMs = endPtsMs;
                                if (beforeOv == 0 && overflowCount[0] > 0) overflowStartMs = endPtsMs;
                            }
                        }
                        codec.releaseOutputBuffer(outIdx, false);
                        if ((bufferInfo.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
                            outputEos = true;
                            break;
                        }
                        if (targetEndMs > 0L && endPtsMs >= targetEndMs) {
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

                if (targetEndMs > 0L && endPtsMs >= targetEndMs) break;
                if (progressed) {
                    idleLoops = 0;
                } else if (++idleLoops > MAX_IDLE_LOOPS) {
                    throw new IOException("audio lookahead codec stalled");
                }
            }

            fillBounds(outTimeBoundsMs, firstPtsMs, endPtsMs);
            return (written == 0 && outputEos) ? -1 : written;
        }

        private static void fillBounds(long[] outBounds, long startMs, long endMs) {
            if (outBounds != null && outBounds.length >= 2) {
                outBounds[0] = startMs >= 0L ? startMs : 0L;
                outBounds[1] = Math.max(outBounds[0], endMs);
            }
        }

        @Override
        public void close() {
            if (codec != null) {
                try { codec.stop(); } catch (Throwable ignored) {}
                try { codec.release(); } catch (Throwable ignored) {}
                codec = null;
            }
            if (extractor != null) {
                try { extractor.release(); } catch (Throwable ignored) {}
                extractor = null;
            }
            if (scopedHttpSource != null) {
                try { scopedHttpSource.close(); } catch (Throwable ignored) {}
                scopedHttpSource = null;
            }
            rawScratch = null;
            inputEos = false;
            outputEos = false;
            resamplePhase[0] = 0.0;
            overflowCount[0] = 0;
            lastDecodedPtsMs = -1L;
        }
    }
}
