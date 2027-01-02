package com.abplayer.xr;

import android.net.Uri;
import androidx.media3.common.C;
import androidx.media3.common.PlaybackException;
import androidx.media3.datasource.BaseDataSource;
import androidx.media3.datasource.DataSource;
import androidx.media3.datasource.DataSourceException;
import androidx.media3.datasource.DataSpec;
import java.io.EOFException;
import java.io.IOException;
import java.net.ConnectException;
import java.net.NoRouteToHostException;
import java.net.SocketTimeoutException;
import java.net.URLDecoder;
import java.net.UnknownHostException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Media3 BaseDataSource(isNetwork=true) for direct SMB2/SMB3 LAN video streaming.
 *
 * Capabilities:
 * - Instant 64-bit random Seek (DataSpec.position) & large-file (>4 GiB) Range reads (DataSpec.length).
 * - 256 KiB read-ahead buffer for low-RTT MP4/MKV container probing & fast scrub seeks.
 * - Live per-slice wire byte progress reporting into Media3 TransferListener (VodLoadControl)
 *   without double-counting read-ahead buffer hits, preventing slow-drip false stall timeouts.
 * - Automatic mid-stream reconnect with bounded retries & backoff, verifying remote file size and
 *   mtime consistency across reconnects and rejecting revoked credentials.
 * - Exclusive pool lease checkout/return + full connect/handshake/read cancellation via CancelHandle.
 */
final class SmbDataSource extends BaseDataSource {
    static final String HEADER_SERVER_ID = "X-ABPlayer-Smb-Server-Id";
    static final int DEFAULT_CONNECT_TIMEOUT_MS = 8_000;
    static final int DEFAULT_READ_TIMEOUT_MS = 15_000;
    static final int READ_AHEAD_BYTES = 256 * 1024;
    static final int MAX_RECONNECT_ATTEMPTS = 3;
    static final int INITIAL_RECONNECT_DELAY_MS = 250;
    static final int MAX_RECONNECT_DELAY_MS = 4_000;

    static final class ParsedUri {
        final String host;
        final int port;
        final String share;
        final String relativePath;

        ParsedUri(String host, int port, String share, String relativePath) {
            this.host = host;
            this.port = port;
            this.share = share;
            this.relativePath = relativePath;
        }
    }

    /**
     * Tracks per-build factory scopes on PlayerAPI.Slot so cancelSlotCalls() immediately
     * cancels old in-flight SMB connects/reads without poisoning subsequent buildSlotMediaSource() calls.
     */
    static final class SlotTracker {
        private final Set<FactoryScope> scopes = Collections.newSetFromMap(new ConcurrentHashMap<>());

        FactoryScope createScope() {
            FactoryScope scope = new FactoryScope(this);
            scopes.add(scope);
            return scope;
        }

        void removeScope(FactoryScope scope) {
            if (scope != null) scopes.remove(scope);
        }

        void cancelAll() {
            for (FactoryScope scope : new ArrayList<>(scopes)) {
                scope.cancelAll();
            }
            scopes.clear();
        }

        int activeCount() {
            int count = 0;
            for (FactoryScope scope : scopes) count += scope.activeCount();
            return count;
        }
    }

    static final class FactoryScope {
        private final SlotTracker parent;
        private final Set<SmbDataSource> active = Collections.newSetFromMap(new ConcurrentHashMap<>());
        private volatile boolean cancelled;

        FactoryScope(SlotTracker parent) {
            this.parent = parent;
        }

        void register(SmbDataSource ds) {
            if (ds == null) return;
            if (cancelled) {
                ds.cancel();
                return;
            }
            active.add(ds);
            if (cancelled) {
                active.remove(ds);
                ds.cancel();
            }
        }

        void unregister(SmbDataSource ds) {
            if (ds != null) active.remove(ds);
        }

        void cancelAll() {
            cancelled = true;
            for (SmbDataSource ds : new ArrayList<>(active)) {
                ds.cancel();
            }
            active.clear();
            if (parent != null) parent.removeScope(this);
        }

        boolean isCancelled() {
            return cancelled;
        }

        int activeCount() {
            return active.size();
        }
    }

    static final class Factory implements DataSource.Factory {
        private final SmbConnectionPool pool;
        private final FactoryScope scope;
        private final String serverId;
        private final int connectTimeoutMs;
        private final int readTimeoutMs;
        private final int reconnectDelayBaseMs;

        Factory(SmbConnectionPool pool, SlotTracker tracker, String serverId,
                int connectTimeoutMs, int readTimeoutMs, int reconnectDelayBaseMs) {
            this.pool = pool != null ? pool : SmbConnectionPool.getInstance();
            this.scope = tracker != null ? tracker.createScope() : null;
            this.serverId = serverId == null ? "" : serverId.trim();
            this.connectTimeoutMs = connectTimeoutMs > 0 ? connectTimeoutMs : DEFAULT_CONNECT_TIMEOUT_MS;
            this.readTimeoutMs = readTimeoutMs > 0 ? readTimeoutMs : DEFAULT_READ_TIMEOUT_MS;
            this.reconnectDelayBaseMs = Math.max(0, reconnectDelayBaseMs);
        }

        @Override
        public DataSource createDataSource() {
            return new SmbDataSource(pool, scope, serverId, connectTimeoutMs, readTimeoutMs, reconnectDelayBaseMs);
        }
    }

    static DataSource.Factory createFactory(SlotTracker tracker, Map<String, String> headers) {
        String serverId = extractServerId(headers);
        return new Factory(SmbConnectionPool.getInstance(), tracker, serverId,
                DEFAULT_CONNECT_TIMEOUT_MS, DEFAULT_READ_TIMEOUT_MS, INITIAL_RECONNECT_DELAY_MS);
    }

    static boolean isSmbUri(String rawUrl) {
        return rawUrl != null && rawUrl.trim().regionMatches(true, 0, "smb://", 0, 6);
    }

    static boolean isSmbUri(Uri uri) {
        return uri != null && "smb".equalsIgnoreCase(uri.getScheme());
    }

    static boolean appliesVodLoadControl(String rawUrl, boolean live, boolean seekable) {
        return !live && seekable && isSmbUri(rawUrl);
    }

    static boolean isValidPlayableSmbUri(Uri uri) {
        try {
            ParsedUri parsed = parseSmbUri(uri);
            return !parsed.relativePath.isEmpty();
        } catch (IOException ex) {
            return false;
        }
    }

    static ParsedUri parseSmbUri(Uri uri) throws IOException {
        if (uri == null || !"smb".equalsIgnoreCase(uri.getScheme())) {
            throw new DataSourceException("Unsupported SMB URI scheme",
                    PlaybackException.ERROR_CODE_IO_BAD_HTTP_STATUS);
        }
        return parseSmbUriString(uri.toString());
    }

    /**
     * Parses smb://host[:port]/share/path enforcing strict traversal & userinfo rejection,
     * while preserving valid filenames containing literal '%' (encoded as %25 in URIs).
     */
    static ParsedUri parseSmbUriString(String raw) throws IOException {
        if (raw == null || !raw.trim().regionMatches(true, 0, "smb://", 0, 6)) {
            throw new DataSourceException("Invalid SMB URI scheme",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }
        String s = raw.trim();
        if (s.indexOf('?') >= 0 || s.indexOf('#') >= 0 || s.indexOf('\\') >= 0 || hasControlChar(s)) {
            throw new DataSourceException("SMB URI contains forbidden characters",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }
        String rest = s.substring(6);
        int slash = rest.indexOf('/');
        if (slash <= 0 || slash >= rest.length() - 1) {
            throw new DataSourceException("SMB URI missing share or path",
                    PlaybackException.ERROR_CODE_IO_FILE_NOT_FOUND);
        }
        String authority = rest.substring(0, slash);
        if (authority.indexOf('@') >= 0) {
            throw new DataSourceException("Embedded credentials forbidden in SMB URI",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }

        String host;
        int port = SmbProtocol.DEFAULT_PORT;
        if (authority.startsWith("[")) {
            int close = authority.indexOf(']');
            if (close <= 1) {
                throw new DataSourceException("Malformed IPv6 SMB host",
                        PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
            }
            host = authority.substring(1, close).toLowerCase(Locale.ROOT);
            if (close < authority.length() - 1) {
                if (authority.charAt(close + 1) != ':') {
                    throw new DataSourceException("Malformed IPv6 SMB port",
                            PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
                }
                port = parseStrictPort(authority.substring(close + 2));
            }
        } else {
            int colon = authority.indexOf(':');
            if (colon >= 0) {
                host = authority.substring(0, colon).toLowerCase(Locale.ROOT);
                port = parseStrictPort(authority.substring(colon + 1));
            } else {
                host = authority.toLowerCase(Locale.ROOT);
            }
        }
        if (host.isEmpty()) {
            throw new DataSourceException("Empty SMB host",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }

        String rawPath = rest.substring(slash + 1);
        String[] rawSegs = rawPath.split("/", -1);
        List<String> decoded = new ArrayList<>(rawSegs.length);
        for (String seg : rawSegs) {
            if (seg.isEmpty()) continue;
            validateSafeSegment(seg);
            String d1 = strictPercentDecode(seg);
            validateSafeSegment(d1);
            // Catch double-encoded traversal (%252e%252e, %252f, %255c, %2500) without rejecting literal '%' (e.g. "100%.mp4").
            if (containsHexPercentEscape(d1)) {
                String d2 = tryPercentDecodeIfValid(d1);
                if (d2 != null) validateSafeSegment(d2);
            }
            decoded.add(d1);
            if (decoded.size() > 33) {
                throw new DataSourceException("SMB path exceeds max depth",
                        PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
            }
        }
        if (decoded.isEmpty()) {
            throw new DataSourceException("SMB URI missing share",
                    PlaybackException.ERROR_CODE_IO_FILE_NOT_FOUND);
        }
        String share = SmbProtocol.validateShareName(decoded.get(0));
        StringBuilder rel = new StringBuilder();
        for (int i = 1; i < decoded.size(); i++) {
            if (rel.length() > 0) rel.append('/');
            rel.append(decoded.get(i));
        }
        return new ParsedUri(host, port, share, rel.toString());
    }

    private static int parseStrictPort(String rawPort) throws IOException {
        try {
            int p = Integer.parseInt(rawPort);
            if (p >= 1 && p <= 65535) return p;
        } catch (NumberFormatException ignored) {
        }
        throw new DataSourceException("Invalid SMB port", PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
    }

    private static String strictPercentDecode(String seg) throws IOException {
        try {
            return URLDecoder.decode(seg.replace("+", "%2B"), StandardCharsets.UTF_8.name());
        } catch (Exception ex) {
            throw new DataSourceException("Malformed percent-encoding in SMB path",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }
    }

    private static boolean containsHexPercentEscape(String s) {
        for (int i = 0; i + 2 < s.length(); i++) {
            if (s.charAt(i) == '%' && isHex(s.charAt(i + 1)) && isHex(s.charAt(i + 2))) {
                return true;
            }
        }
        return false;
    }

    private static boolean isHex(char c) {
        return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    }

    private static String tryPercentDecodeIfValid(String s) {
        try {
            return URLDecoder.decode(s.replace("+", "%2B"), StandardCharsets.UTF_8.name());
        } catch (Exception ignored) {
            return null;
        }
    }

    private static void validateSafeSegment(String seg) throws IOException {
        if (seg.isEmpty() || ".".equals(seg) || "..".equals(seg)
                || seg.indexOf('/') >= 0 || seg.indexOf('\\') >= 0 || hasControlChar(seg)) {
            throw new DataSourceException("SMB path traversal rejected",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }
        for (int i = 0; i < seg.length(); i++) {
            char c = seg.charAt(i);
            if (c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') {
                throw new DataSourceException("SMB path contains illegal character",
                        PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
            }
        }
    }

    private static boolean hasControlChar(String s) {
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if (c < 0x20 || c == 0x7F) return true;
        }
        return false;
    }

    private static String extractServerId(Map<String, String> headers) {
        if (headers == null || headers.isEmpty()) return "";
        for (Map.Entry<String, String> kv : headers.entrySet()) {
            if (kv.getKey() != null && HEADER_SERVER_ID.equalsIgnoreCase(kv.getKey().trim())) {
                return kv.getValue() == null ? "" : kv.getValue().trim();
            }
        }
        return "";
    }

    // --- Instance state ---

    private final SmbConnectionPool pool;
    private final FactoryScope scope;
    private final String defaultServerId;
    private final int connectTimeoutMs;
    private final int readTimeoutMs;
    private final int reconnectDelayBaseMs;
    private final AtomicBoolean cancelled = new AtomicBoolean(false);
    private final SmbProtocol.CancelHandle cancelHandle = new SmbProtocol.CancelHandle();
    private final byte[] readAheadBuf = new byte[READ_AHEAD_BYTES];

    private Uri currentUri;
    private ParsedUri parsedUri;
    private SmbConnectionPool.ServerConfig serverConfig;
    private volatile SmbConnectionPool.Lease activeLease;
    private SmbProtocol.FileHandle fileHandle;
    private long fileSize = C.LENGTH_UNSET;
    private long fileModifiedUtcMs;
    private long currentOffset;
    private long bytesRemaining;
    private int bufPos;
    private int bufLen;
    private boolean opened;
    private boolean sessionHealthy;
    private volatile Thread blockingThread;

    SmbDataSource(SmbConnectionPool pool, FactoryScope scope, String serverId,
            int connectTimeoutMs, int readTimeoutMs, int reconnectDelayBaseMs) {
        super(/* isNetwork= */ true);
        this.pool = pool != null ? pool : SmbConnectionPool.getInstance();
        this.scope = scope;
        this.defaultServerId = serverId == null ? "" : serverId.trim();
        this.connectTimeoutMs = connectTimeoutMs;
        this.readTimeoutMs = readTimeoutMs;
        this.reconnectDelayBaseMs = reconnectDelayBaseMs;
    }

    void cancel() {
        cancelled.set(true);
        cancelHandle.cancel();
        SmbConnectionPool.Lease lease = activeLease;
        if (lease != null) {
            lease.abortNow();
        }
        Thread t = blockingThread;
        if (t != null) t.interrupt();
    }

    private boolean isCancelled() {
        return cancelled.get() || cancelHandle.isCancelled() || (scope != null && scope.isCancelled());
    }

    @Override
    public long open(DataSpec dataSpec) throws IOException {
        if (dataSpec == null || dataSpec.uri == null) {
            throw new DataSourceException("Null SMB DataSpec", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
        }
        if (isCancelled()) {
            throw new DataSourceException("SMB load cancelled", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
        }

        currentUri = dataSpec.uri;
        parsedUri = parseSmbUri(currentUri);
        if (parsedUri.relativePath.isEmpty()) {
            throw new DataSourceException("SMB URI points to share root",
                    PlaybackException.ERROR_CODE_IO_FILE_NOT_FOUND);
        }

        // Strict serverId binding: require explicit non-empty factory serverId AND header match if present.
        String headerSid = extractServerId(dataSpec.httpRequestHeaders);
        String resolvedSid = defaultServerId;
        if (resolvedSid.isEmpty() || (!headerSid.isEmpty() && !resolvedSid.equals(headerSid))) {
            throw new DataSourceException("Missing or mismatched SMB server binding",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }

        serverConfig = pool.resolveServerForUri(resolvedSid, parsedUri.host, parsedUri.port);
        if (serverConfig == null) {
            throw new DataSourceException("Unregistered or mismatched SMB server authority",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }

        if (scope != null) scope.register(this);
        boolean openCompleted = false;
        try {
            if (isCancelled()) {
                throw new DataSourceException("SMB load cancelled", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
            }
            transferInitializing(dataSpec);

            openRemoteWithReconnect();
            if (isCancelled()) {
                closeInternal(false);
                throw new DataSourceException("SMB load cancelled", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
            }

            long pos = dataSpec.position;
            if (pos < 0L || pos > fileSize) {
                closeInternal(true);
                throw new DataSourceException(PlaybackException.ERROR_CODE_IO_READ_POSITION_OUT_OF_RANGE);
            }

            currentOffset = pos;
            bufPos = 0;
            bufLen = 0;
            if (dataSpec.length != C.LENGTH_UNSET) {
                bytesRemaining = Math.min(dataSpec.length, fileSize - pos);
            } else {
                bytesRemaining = fileSize - pos;
            }

            opened = true;
            sessionHealthy = true;
            transferStarted(dataSpec);
            openCompleted = true;
            return bytesRemaining;
        } finally {
            if (!openCompleted && scope != null) {
                scope.unregister(this);
            }
        }
    }

    @Override
    public int read(byte[] buffer, int offset, int length) throws IOException {
        if (length == 0) return 0;
        if (bytesRemaining == 0L) return C.RESULT_END_OF_INPUT;
        if (isCancelled()) {
            sessionHealthy = false;
            throw new DataSourceException("SMB read cancelled", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
        }

        // Fast path: serve from read-ahead buffer (network bytes were already metered on wire arrival).
        if (bufPos < bufLen) {
            int avail = bufLen - bufPos;
            int toCopy = (int) Math.min(Math.min(length, avail), bytesRemaining);
            System.arraycopy(readAheadBuf, bufPos, buffer, offset, toCopy);
            bufPos += toCopy;
            bytesRemaining -= toCopy;
            return toCopy;
        }

        // Large request: read directly into caller buffer to avoid an intermediate copy.
        int maxWanted = (int) Math.min(length, bytesRemaining);
        if (maxWanted >= READ_AHEAD_BYTES) {
            int n = readRemoteWithReconnect(buffer, offset, maxWanted);
            if (n <= 0) {
                throw new DataSourceException("Unexpected early EOF on SMB stream",
                        new EOFException("SMB stream truncated"),
                        PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED);
            }
            currentOffset += n;
            bytesRemaining -= n;
            return n;
        }

        // Small request: refill bounded read-ahead buffer in a single SMB READ RTT.
        int fetchLen = (int) Math.min(READ_AHEAD_BYTES, bytesRemaining);
        int filled = readRemoteWithReconnect(readAheadBuf, 0, fetchLen);
        if (filled <= 0) {
            throw new DataSourceException("Unexpected early EOF on SMB stream",
                    new EOFException("SMB stream truncated"),
                    PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED);
        }
        currentOffset += filled;
        bufPos = 0;
        bufLen = filled;

        int toCopy = (int) Math.min(Math.min(length, filled), bytesRemaining);
        System.arraycopy(readAheadBuf, 0, buffer, offset, toCopy);
        bufPos = toCopy;
        bytesRemaining -= toCopy;
        return toCopy;
    }

    private void openRemoteWithReconnect() throws IOException {
        IOException lastError = null;
        for (int attempt = 0; attempt <= MAX_RECONNECT_ATTEMPTS; attempt++) {
            if (isCancelled()) {
                throw new DataSourceException("SMB open cancelled", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
            }
            if (!pool.isConfigCurrent(serverConfig)) {
                throw new DataSourceException("SMB server credentials revoked",
                        PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
            }
            if (attempt > 0) {
                sleepBackoff(attempt - 1);
            }
            SmbConnectionPool.Lease lease = null;
            try {
                lease = pool.acquire(serverConfig, parsedUri.share, connectTimeoutMs, readTimeoutMs, cancelHandle);
                activeLease = lease;
                cancelHandle.attach(lease.session);
                if (isCancelled()) {
                    throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.CANCELLED, 0, "SMB open cancelled");
                }
                if (!pool.isConfigCurrent(serverConfig)) {
                    throw new DataSourceException("SMB server credentials revoked",
                            PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
                }
                SmbProtocol.FileHandle handle = lease.session.openFileReadOnly(lease.tree, parsedUri.relativePath);
                cancelHandle.detach(lease.session);
                fileHandle = handle;
                fileSize = handle.fileSize;
                fileModifiedUtcMs = handle.modifiedUtcMs;
                sessionHealthy = true;
                return;
            } catch (IOException ex) {
                if (lease != null) cancelHandle.detach(lease.session);
                lastError = ex;
                sessionHealthy = false;
                discardActiveHandle();
                if (!isRetryableIoError(ex) || attempt == MAX_RECONNECT_ATTEMPTS) {
                    throw mapToDataSourceException(ex);
                }
            }
        }
        throw mapToDataSourceException(lastError);
    }

    private int readRemoteWithReconnect(byte[] dest, int destOffset, int length) throws IOException {
        IOException lastError = null;
        for (int attempt = 0; attempt <= MAX_RECONNECT_ATTEMPTS; attempt++) {
            if (isCancelled()) {
                sessionHealthy = false;
                throw new DataSourceException("SMB read cancelled", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
            }
            if (attempt > 0) {
                sleepBackoff(attempt - 1);
            }
            SmbConnectionPool.Lease lease = null;
            try {
                if (attempt > 0 || activeLease == null || fileHandle == null) {
                    reopenAtCurrentOffset();
                }
                lease = activeLease;
                SmbProtocol.FileHandle handle = fileHandle;
                cancelHandle.attach(lease.session);
                final int[] wireReported = new int[] { 0 };
                int n = lease.session.readFile(lease.tree, handle, currentOffset, dest, destOffset, length,
                        delta -> {
                            wireReported[0] += delta;
                            bytesTransferred(delta);
                        });
                cancelHandle.detach(lease.session);
                if (n > wireReported[0]) {
                    bytesTransferred(n - wireReported[0]);
                }
                sessionHealthy = true;
                return n;
            } catch (IOException ex) {
                if (lease != null) cancelHandle.detach(lease.session);
                lastError = ex;
                sessionHealthy = false;
                discardActiveHandle();
                if (!isRetryableIoError(ex) || attempt == MAX_RECONNECT_ATTEMPTS) {
                    throw mapToDataSourceException(ex);
                }
            }
        }
        throw mapToDataSourceException(lastError);
    }

    private void reopenAtCurrentOffset() throws IOException {
        discardActiveHandle();
        if (isCancelled()) {
            throw new DataSourceException("SMB reconnect cancelled", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
        }
        if (!pool.isConfigCurrent(serverConfig)) {
            throw new DataSourceException("SMB server credentials revoked",
                    PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
        }
        SmbConnectionPool.Lease lease = null;
        try {
            lease = pool.acquire(serverConfig, parsedUri.share, connectTimeoutMs, readTimeoutMs, cancelHandle);
            activeLease = lease;
            cancelHandle.attach(lease.session);
            if (!pool.isConfigCurrent(serverConfig)) {
                throw new DataSourceException("SMB server credentials revoked",
                        PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
            }
            SmbProtocol.FileHandle handle = lease.session.openFileReadOnly(lease.tree, parsedUri.relativePath);
            cancelHandle.detach(lease.session);
            // Guard against silent splicing if the remote file was replaced or resized during disconnect.
            if (handle.fileSize != fileSize
                    || (fileModifiedUtcMs > 0L && handle.modifiedUtcMs > 0L && handle.modifiedUtcMs != fileModifiedUtcMs)) {
                boolean closeOk = false;
                try {
                    cancelHandle.attach(lease.session);
                    lease.session.closeFile(lease.tree, handle);
                    closeOk = true;
                } catch (IOException ignored) {
                    closeOk = false;
                } finally {
                    cancelHandle.detach(lease.session);
                }
                if (closeOk && !isCancelled() && pool.isConfigCurrent(serverConfig)) {
                    lease.releaseHealthy();
                } else {
                    lease.discard();
                }
                activeLease = null;
                throw new DataSourceException("Remote SMB file changed during reconnect",
                        PlaybackException.ERROR_CODE_IO_READ_POSITION_OUT_OF_RANGE);
            }
            fileHandle = handle;
            sessionHealthy = true;
        } catch (IOException ex) {
            if (lease != null) cancelHandle.detach(lease.session);
            if (lease != null && activeLease == lease) {
                lease.discard();
                activeLease = null;
            }
            throw ex;
        }
    }

    private void discardActiveHandle() {
        fileHandle = null;
        SmbConnectionPool.Lease lease = activeLease;
        activeLease = null;
        if (lease != null) {
            cancelHandle.detach(lease.session);
            lease.discard();
        }
    }

    private void sleepBackoff(int retryIndex) throws IOException {
        if (reconnectDelayBaseMs <= 0) return;
        long delay = Math.min(MAX_RECONNECT_DELAY_MS, (long) reconnectDelayBaseMs << Math.min(retryIndex, 4));
        blockingThread = Thread.currentThread();
        try {
            Thread.sleep(delay);
        } catch (InterruptedException ie) {
            Thread.currentThread().interrupt();
            throw new DataSourceException("SMB reconnect interrupted", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
        } finally {
            blockingThread = null;
        }
        if (isCancelled()) {
            throw new DataSourceException("SMB reconnect cancelled", PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
        }
    }

    private boolean isRetryableIoError(IOException ex) {
        if (isCancelled()) return false;
        if (ex instanceof DataSourceException) return false;
        if (ex instanceof SmbProtocol.SmbException) {
            return ((SmbProtocol.SmbException) ex).isRetryable();
        }
        for (Throwable t = ex; t != null; t = t.getCause()) {
            if (t instanceof UnknownHostException) return false;
        }
        return true;
    }

    private static IOException mapToDataSourceException(IOException ex) {
        if (ex instanceof DataSourceException) return ex;
        if (ex instanceof SmbProtocol.SmbException) {
            SmbProtocol.SmbException se = (SmbProtocol.SmbException) ex;
            switch (se.kind) {
                case NOT_FOUND:
                case BAD_SHARE:
                    return new DataSourceException(se.getMessage(), PlaybackException.ERROR_CODE_IO_FILE_NOT_FOUND);
                case AUTH:
                case ACCESS_DENIED:
                case INVALID_PATH:
                    return new DataSourceException(se.getMessage(), PlaybackException.ERROR_CODE_IO_NO_PERMISSION);
                case CANCELLED:
                    return new DataSourceException(se.getMessage(), PlaybackException.ERROR_CODE_IO_UNSPECIFIED);
                default:
                    return new DataSourceException(se.getMessage(), PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED);
            }
        }
        for (Throwable t = ex; t != null; t = t.getCause()) {
            if (t instanceof UnknownHostException || t instanceof SocketTimeoutException
                    || t instanceof ConnectException || t instanceof NoRouteToHostException) {
                return new DataSourceException("SMB network I/O failed", t,
                        t instanceof SocketTimeoutException
                                ? PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_TIMEOUT
                                : PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED);
            }
        }
        return new DataSourceException("SMB read failed", PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED);
    }

    @Override
    public Uri getUri() {
        return currentUri;
    }

    @Override
    public void close() {
        closeInternal(false);
    }

    private void closeInternal(boolean keepHealthyOnPreOpenFailure) {
        SmbConnectionPool.Lease lease = activeLease;
        SmbProtocol.FileHandle handle = fileHandle;
        fileHandle = null;
        bufPos = 0;
        bufLen = 0;
        try {
            if (lease != null) {
                boolean healthy = (sessionHealthy || keepHealthyOnPreOpenFailure) && !isCancelled();
                if (handle != null && healthy) {
                    try {
                        cancelHandle.attach(lease.session);
                        lease.session.closeFile(lease.tree, handle);
                    } catch (IOException ex) {
                        healthy = false;
                    } finally {
                        cancelHandle.detach(lease.session);
                    }
                }
                if (isCancelled() || (serverConfig != null && !pool.isConfigCurrent(serverConfig))) {
                    healthy = false;
                }
                if (healthy) lease.releaseHealthy();
                else lease.discard();
            }
        } finally {
            if (lease != null) cancelHandle.detach(lease.session);
            activeLease = null;
            if (scope != null) scope.unregister(this);
            currentUri = null;
            parsedUri = null;
            if (opened) {
                opened = false;
                transferEnded();
            }
        }
    }
}
