package com.abplayer.xr;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Deque;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Iterator;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Thread-safe SMB2/SMB3 runtime credential registry and idle-session connection pool.
 *
 * Design invariants:
 * - Each active reader/browser checks out an exclusive Session lease with atomic one-shot
 *   release/discard/abort terminal state (a returned lease can NEVER close a reused session).
 * - Idle eviction and graceful teardown run asynchronously on a daemon executor so Unity/Android
 *   main threads never block on unresponsive NAS sockets.
 * - resolveServerForUri strictly requires an explicit non-empty serverId AND matching host:port;
 *   implicit host-only credential fallback is forbidden.
 * - Deleting or rotating credentials for a serverId immediately aborts active leases carrying the
 *   revoked fingerprint and prevents in-flight readers from re-authenticating with stale credentials.
 */
final class SmbConnectionPool {
    static final long IDLE_TTL_MS = 45_000L;
    static final int MAX_IDLE_PER_SERVER = 2;
    static final int MAX_TOTAL_IDLE = 8;

    private static final SmbConnectionPool INSTANCE = new SmbConnectionPool();
    private static final ExecutorService CLEANUP_EXECUTOR = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "smb-pool-cleanup");
        t.setDaemon(true);
        return t;
    });

    static SmbConnectionPool getInstance() {
        return INSTANCE;
    }

    static final class ServerConfig {
        final String serverId;
        final String host;
        final int port;
        final boolean guestMode;
        final String domain;
        final String username;
        private final String password;
        final String authFingerprint;

        ServerConfig(String serverId, String host, int port, boolean guestMode,
                String domain, String username, String password) {
            this.serverId = serverId == null ? "" : serverId.trim();
            this.host = host == null ? "" : host.trim().toLowerCase(Locale.ROOT);
            this.port = port > 0 ? port : SmbProtocol.DEFAULT_PORT;
            this.guestMode = guestMode;
            this.domain = domain == null ? "" : domain.trim();
            this.username = username == null ? "" : username.trim();
            this.password = guestMode ? "" : (password == null ? "" : password);
            this.authFingerprint = computeFingerprint(this.host, this.port, this.guestMode,
                    this.domain, this.username, this.password);
        }

        String password() {
            return password;
        }

        String poolKey() {
            return serverId + "|" + authFingerprint;
        }

        boolean matchesAuthority(String uriHost, int uriPort) {
            if (uriHost == null || uriHost.trim().isEmpty()) return false;
            String normalized = normalizeAuthorityHost(uriHost);
            int normalizedPort = uriPort > 0 ? uriPort : SmbProtocol.DEFAULT_PORT;
            return this.host.equalsIgnoreCase(normalized) && this.port == normalizedPort;
        }

        private static String normalizeAuthorityHost(String raw) {
            String s = raw.trim().toLowerCase(Locale.ROOT);
            if (s.startsWith("[") && s.endsWith("]") && s.length() > 2) {
                s = s.substring(1, s.length() - 1);
            }
            return s;
        }

        private static String computeFingerprint(String host, int port, boolean guest,
                String domain, String user, String pass) {
            try {
                MessageDigest sha = MessageDigest.getInstance("SHA-256");
                sha.update((host + ":" + port + ":" + (guest ? "1" : "0") + ":" + domain + "\\" + user + ":")
                        .getBytes(StandardCharsets.UTF_8));
                sha.update(pass.getBytes(StandardCharsets.UTF_8));
                byte[] d = sha.digest();
                StringBuilder sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++) sb.append(String.format(Locale.ROOT, "%02x", d[i] & 0xFF));
                return sb.toString();
            } catch (Exception ex) {
                return Integer.toHexString((host + ":" + port + ":" + user).hashCode());
            }
        }
    }

    private static final class PooledEntry {
        final String poolKey;
        final String serverId;
        final SmbProtocol.Session session;
        final Map<String, SmbProtocol.TreeHandle> trees = new HashMap<>();
        long lastUsedMs;

        PooledEntry(String poolKey, String serverId, SmbProtocol.Session session) {
            this.poolKey = poolKey;
            this.serverId = serverId;
            this.session = session;
            this.lastUsedMs = System.currentTimeMillis();
        }

        SmbProtocol.TreeHandle getOrConnectTree(String shareName) throws IOException {
            String key = shareName.toLowerCase(Locale.ROOT);
            SmbProtocol.TreeHandle existing = trees.get(key);
            if (existing != null) return existing;
            SmbProtocol.TreeHandle created = session.treeConnect(shareName);
            trees.put(key, created);
            return created;
        }

        void closeGracefully() {
            for (SmbProtocol.TreeHandle t : trees.values()) {
                session.treeDisconnect(t);
            }
            trees.clear();
            session.logoffQuietly();
            session.close();
        }

        void closeImmediate() {
            trees.clear();
            session.close();
        }
    }

    final class Lease implements AutoCloseable {
        final ServerConfig config;
        final SmbProtocol.Session session;
        final SmbProtocol.TreeHandle tree;
        private final PooledEntry entry;
        private final AtomicBoolean terminal = new AtomicBoolean(false);

        private Lease(ServerConfig config, PooledEntry entry, SmbProtocol.TreeHandle tree) {
            this.config = config;
            this.entry = entry;
            this.session = entry.session;
            this.tree = tree;
        }

        void releaseHealthy() {
            if (!terminal.compareAndSet(false, true)) return;
            returnEntry(this, entry, true);
        }

        void discard() {
            if (!terminal.compareAndSet(false, true)) return;
            returnEntry(this, entry, false);
        }

        /**
         * Immediately closes the underlying socket if and only if this lease is STILL active.
         * Calling abortNow() after releaseHealthy() is a guaranteed no-op (prevents stale
         * directory/thumbnail cancel callbacks from killing a reused playback session).
         */
        void abortNow() {
            if (!terminal.compareAndSet(false, true)) return;
            synchronized (poolLock) {
                activeLeases.remove(this);
            }
            entry.closeImmediate();
        }

        @Override
        public void close() {
            discard();
        }
    }

    private static final class InFlightHandshake {
        final String serverId;
        final String authFingerprint;
        final SmbProtocol.CancelHandle cancelHandle = new SmbProtocol.CancelHandle();

        InFlightHandshake(String serverId, String authFingerprint) {
            this.serverId = serverId;
            this.authFingerprint = authFingerprint;
        }

        void abort() {
            cancelHandle.cancel();
        }
    }

    private final ConcurrentHashMap<String, ServerConfig> registry = new ConcurrentHashMap<>();
    private final Object poolLock = new Object();
    private final Map<String, Deque<PooledEntry>> idleByKey = new HashMap<>();
    private final Set<Lease> activeLeases = Collections.newSetFromMap(new ConcurrentHashMap<>());
    private final Set<InFlightHandshake> inFlightHandshakes = new HashSet<>();
    private int totalIdle;

    SmbConnectionPool() {}

    void registerServer(String serverId, String host, int port, String authMode,
            String domain, String username, String password) {
        if (serverId == null || serverId.trim().isEmpty() || host == null || host.trim().isEmpty()) return;
        boolean guest = authMode == null || authMode.trim().isEmpty()
                || "guest".equalsIgnoreCase(authMode.trim())
                || "anonymous".equalsIgnoreCase(authMode.trim());
        ServerConfig next = new ServerConfig(serverId, host, port, guest, domain, username, password);
        ServerConfig prev;
        synchronized (poolLock) {
            prev = registry.put(next.serverId, next);
        }
        if (prev != null && !prev.authFingerprint.equals(next.authFingerprint)) {
            evictServer(next.serverId, next.authFingerprint);
        }
    }

    void unregisterServer(String serverId) {
        if (serverId == null || serverId.trim().isEmpty()) return;
        String sid = serverId.trim();
        synchronized (poolLock) {
            registry.remove(sid);
        }
        evictServer(sid, null);
    }

    void clearRegistryAndPool() {
        synchronized (poolLock) {
            registry.clear();
        }
        closeAll();
    }

    ServerConfig getRegisteredServer(String serverId) {
        if (serverId == null || serverId.trim().isEmpty()) return null;
        return registry.get(serverId.trim());
    }

    /**
     * Strictly requires an explicit non-empty serverId AND exact host:port match.
     * Never falls back to host-only credential lookup.
     */
    ServerConfig resolveServerForUri(String serverId, String uriHost, int uriPort) {
        if (serverId == null || serverId.trim().isEmpty()) return null;
        ServerConfig cfg = registry.get(serverId.trim());
        if (cfg != null && cfg.matchesAuthority(uriHost, uriPort)) {
            return cfg;
        }
        return null;
    }

    boolean isConfigCurrent(ServerConfig cfg) {
        if (cfg == null || cfg.serverId.isEmpty()) return false;
        ServerConfig live = registry.get(cfg.serverId);
        return live != null && live.authFingerprint.equals(cfg.authFingerprint);
    }

    Lease acquire(ServerConfig config, String shareName, int connectTimeoutMs, int readTimeoutMs) throws IOException {
        return acquire(config, shareName, connectTimeoutMs, readTimeoutMs, null);
    }

    Lease acquire(ServerConfig config, String shareName, int connectTimeoutMs, int readTimeoutMs,
            SmbProtocol.CancelHandle cancelHandle) throws IOException {
        if (config == null || !isConfigCurrent(config)) {
            throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                    "SMB server configuration revoked or unavailable");
        }
        if (cancelHandle != null) cancelHandle.checkCancelled();

        PooledEntry entry = takeIdle(config.poolKey());
        if (entry != null) {
            InFlightHandshake reuseTrack = new InFlightHandshake(config.serverId, config.authFingerprint);
            java.io.Closeable cancelBridge = reuseTrack::abort;
            boolean registered = false;
            synchronized (poolLock) {
                if (isConfigCurrent(config)) {
                    inFlightHandshakes.add(reuseTrack);
                    registered = true;
                }
            }
            if (!registered) {
                entry.closeImmediate();
                throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                        "SMB server configuration revoked");
            }
            try {
                if (cancelHandle != null) cancelHandle.attach(cancelBridge);
                reuseTrack.cancelHandle.attach(entry.session);
                SmbProtocol.TreeHandle tree = shareName != null && !shareName.isEmpty()
                        ? entry.getOrConnectTree(shareName) : null;
                reuseTrack.cancelHandle.detach(entry.session);
                reuseTrack.cancelHandle.checkCancelled();
                if (cancelHandle != null) cancelHandle.checkCancelled();
                Lease lease = null;
                synchronized (poolLock) {
                    inFlightHandshakes.remove(reuseTrack);
                    if (isConfigCurrent(config) && !reuseTrack.cancelHandle.isCancelled()
                            && (cancelHandle == null || !cancelHandle.isCancelled())) {
                        lease = new Lease(config, entry, tree);
                        activeLeases.add(lease);
                    }
                }
                if (cancelHandle != null) cancelHandle.detach(cancelBridge);
                if (lease == null) {
                    entry.closeImmediate();
                    if (cancelHandle != null && cancelHandle.isCancelled()) {
                        throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.CANCELLED, 0, "SMB acquire cancelled");
                    }
                    throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                            "SMB server configuration revoked");
                }
                return lease;
            } catch (Throwable stale) {
                reuseTrack.cancelHandle.detach(entry.session);
                if (cancelHandle != null) cancelHandle.detach(cancelBridge);
                synchronized (poolLock) { inFlightHandshakes.remove(reuseTrack); }
                entry.closeImmediate();
                if (cancelHandle != null && cancelHandle.isCancelled()) {
                    throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.CANCELLED, 0, "SMB acquire cancelled");
                }
                if (!isConfigCurrent(config)) {
                    throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                            "SMB server configuration revoked");
                }
                if (stale instanceof SmbProtocol.SmbException && !((SmbProtocol.SmbException) stale).isRetryable()) {
                    throw (SmbProtocol.SmbException) stale;
                }
            }
        }

        if (cancelHandle != null) cancelHandle.checkCancelled();
        InFlightHandshake inFlight = new InFlightHandshake(config.serverId, config.authFingerprint);
        java.io.Closeable cancelBridge = inFlight::abort;
        synchronized (poolLock) {
            if (!isConfigCurrent(config)) {
                throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                        "SMB server configuration revoked or unavailable");
            }
            inFlightHandshakes.add(inFlight);
        }

        SmbProtocol.Session session = null;
        PooledEntry fresh = null;
        try {
            if (cancelHandle != null) cancelHandle.attach(cancelBridge);
            inFlight.cancelHandle.checkCancelled();
            session = new SmbProtocol.Session(
                    config.host, config.port, connectTimeoutMs, readTimeoutMs, inFlight.cancelHandle);
            fresh = new PooledEntry(config.poolKey(), config.serverId, session);
            inFlight.cancelHandle.attach(session);
            session.negotiate();
            inFlight.cancelHandle.checkCancelled();
            if (cancelHandle != null) cancelHandle.checkCancelled();
            if (!isConfigCurrent(config)) {
                throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                        "SMB server configuration revoked before authentication");
            }
            session.authenticate(config.domain, config.username, config.password(), config.guestMode);
            inFlight.cancelHandle.checkCancelled();
            if (cancelHandle != null) cancelHandle.checkCancelled();
            if (!isConfigCurrent(config)) {
                throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                        "SMB server configuration revoked during authentication");
            }
            SmbProtocol.TreeHandle tree = shareName != null && !shareName.isEmpty()
                    ? fresh.getOrConnectTree(shareName) : null;
            inFlight.cancelHandle.detach(session);
            inFlight.cancelHandle.checkCancelled();
            if (cancelHandle != null) cancelHandle.checkCancelled();

            Lease lease = null;
            synchronized (poolLock) {
                inFlightHandshakes.remove(inFlight);
                if (isConfigCurrent(config) && !inFlight.cancelHandle.isCancelled()
                        && (cancelHandle == null || !cancelHandle.isCancelled())) {
                    lease = new Lease(config, fresh, tree);
                    activeLeases.add(lease);
                }
            }
            if (cancelHandle != null) cancelHandle.detach(cancelBridge);
            if (lease == null) {
                fresh.closeImmediate();
                if (cancelHandle != null && cancelHandle.isCancelled()) {
                    throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.CANCELLED, 0, "SMB acquire cancelled");
                }
                throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                        "SMB server configuration revoked during connect");
            }
            return lease;
        } catch (Throwable ex) {
            if (session != null) inFlight.cancelHandle.detach(session);
            if (cancelHandle != null) cancelHandle.detach(cancelBridge);
            synchronized (poolLock) { inFlightHandshakes.remove(inFlight); }
            if (fresh != null) fresh.closeImmediate();
            else if (session != null) session.close();
            if (cancelHandle != null && cancelHandle.isCancelled()) {
                throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.CANCELLED, 0, "SMB acquire cancelled");
            }
            if (!isConfigCurrent(config)) {
                throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.AUTH, SmbProtocol.STATUS_ACCESS_DENIED,
                        "SMB server configuration revoked during connect");
            }
            if (ex instanceof IOException) throw (IOException) ex;
            throw new SmbProtocol.SmbException(SmbProtocol.ErrorKind.PROTOCOL, 0, "SMB session setup failed", ex);
        }
    }

    private PooledEntry takeIdle(String poolKey) {
        long now = System.currentTimeMillis();
        List<PooledEntry> expired;
        PooledEntry candidate = null;
        synchronized (poolLock) {
            expired = collectExpiredLocked(now);
            Deque<PooledEntry> q = idleByKey.get(poolKey);
            while (q != null && !q.isEmpty()) {
                PooledEntry e = q.pollFirst();
                totalIdle--;
                if (e.session.isClosed()) {
                    if (expired == null) expired = new ArrayList<>();
                    expired.add(e);
                } else {
                    candidate = e;
                    break;
                }
            }
            if (q != null && q.isEmpty()) idleByKey.remove(poolKey);
        }
        closeEntriesAsync(expired);
        return candidate;
    }

    private void returnEntry(Lease lease, PooledEntry entry, boolean healthy) {
        if (!healthy || entry.session.isClosed()) {
            synchronized (poolLock) {
                activeLeases.remove(lease);
            }
            entry.closeImmediate();
            return;
        }

        List<PooledEntry> evicted = null;
        boolean accepted = false;
        synchronized (poolLock) {
            activeLeases.remove(lease);
            ServerConfig current = registry.get(entry.serverId);
            if (current != null && current.poolKey().equals(entry.poolKey)) {
                evicted = collectExpiredLocked(System.currentTimeMillis());
                Deque<PooledEntry> q = idleByKey.get(entry.poolKey);
                if (q == null) {
                    q = new ArrayDeque<>();
                    idleByKey.put(entry.poolKey, q);
                }
                if (q.size() < MAX_IDLE_PER_SERVER) {
                    entry.lastUsedMs = System.currentTimeMillis();
                    q.addFirst(entry);
                    totalIdle++;
                    accepted = true;
                    while (totalIdle > MAX_TOTAL_IDLE) {
                        PooledEntry oldest = removeOldestIdleLocked();
                        if (oldest == null) break;
                        if (evicted == null) evicted = new ArrayList<>();
                        evicted.add(oldest);
                    }
                }
            }
        }
        closeEntriesAsync(evicted);
        if (!accepted) {
            closeEntriesAsync(Collections.singletonList(entry));
        }
    }

    void evictServer(String serverId) {
        evictServer(serverId, null);
    }

    private void evictServer(String serverId, String keepFingerprint) {
        if (serverId == null || serverId.isEmpty()) return;
        List<PooledEntry> toClose = new ArrayList<>();
        List<InFlightHandshake> toAbortHandshakes = new ArrayList<>();
        List<Lease> toAbortLeases = new ArrayList<>();
        synchronized (poolLock) {
            Iterator<Map.Entry<String, Deque<PooledEntry>>> it = idleByKey.entrySet().iterator();
            while (it.hasNext()) {
                Map.Entry<String, Deque<PooledEntry>> kv = it.next();
                Deque<PooledEntry> q = kv.getValue();
                Iterator<PooledEntry> qit = q.iterator();
                while (qit.hasNext()) {
                    PooledEntry e = qit.next();
                    if (serverId.equals(e.serverId)
                            && (keepFingerprint == null || !e.poolKey.endsWith("|" + keepFingerprint))) {
                        qit.remove();
                        totalIdle--;
                        toClose.add(e);
                    }
                }
                if (q.isEmpty()) it.remove();
            }
            Iterator<InFlightHandshake> hit = inFlightHandshakes.iterator();
            while (hit.hasNext()) {
                InFlightHandshake h = hit.next();
                if (serverId.equals(h.serverId)
                        && (keepFingerprint == null || !keepFingerprint.equals(h.authFingerprint))) {
                    hit.remove();
                    toAbortHandshakes.add(h);
                }
            }
            for (Lease lease : activeLeases) {
                if (serverId.equals(lease.config.serverId)
                        && (keepFingerprint == null || !keepFingerprint.equals(lease.config.authFingerprint))) {
                    toAbortLeases.add(lease);
                }
            }
        }
        closeEntriesAsync(toClose);
        for (InFlightHandshake h : toAbortHandshakes) {
            h.abort();
        }
        for (Lease lease : toAbortLeases) {
            lease.abortNow();
        }
    }

    void closeIdle() {
        List<PooledEntry> toClose = new ArrayList<>();
        synchronized (poolLock) {
            for (Deque<PooledEntry> q : idleByKey.values()) {
                toClose.addAll(q);
            }
            idleByKey.clear();
            totalIdle = 0;
        }
        closeEntriesAsync(toClose);
    }

    void closeAll() {
        closeIdle();
        List<InFlightHandshake> toAbortHandshakes;
        List<Lease> toAbortLeases;
        synchronized (poolLock) {
            toAbortHandshakes = new ArrayList<>(inFlightHandshakes);
            inFlightHandshakes.clear();
            toAbortLeases = new ArrayList<>(activeLeases);
        }
        for (InFlightHandshake h : toAbortHandshakes) {
            h.abort();
        }
        for (Lease lease : toAbortLeases) {
            lease.abortNow();
        }
        activeLeases.clear();
    }

    int getIdleCount() {
        synchronized (poolLock) {
            return totalIdle;
        }
    }

    int getActiveLeaseCount() {
        return activeLeases.size();
    }

    private List<PooledEntry> collectExpiredLocked(long nowMs) {
        List<PooledEntry> expired = null;
        Iterator<Map.Entry<String, Deque<PooledEntry>>> it = idleByKey.entrySet().iterator();
        while (it.hasNext()) {
            Deque<PooledEntry> q = it.next().getValue();
            Iterator<PooledEntry> qit = q.iterator();
            while (qit.hasNext()) {
                PooledEntry e = qit.next();
                if (e.session.isClosed() || nowMs - e.lastUsedMs > IDLE_TTL_MS) {
                    qit.remove();
                    totalIdle--;
                    if (expired == null) expired = new ArrayList<>();
                    expired.add(e);
                }
            }
            if (q.isEmpty()) it.remove();
        }
        return expired;
    }

    private PooledEntry removeOldestIdleLocked() {
        PooledEntry oldest = null;
        String oldestKey = null;
        for (Map.Entry<String, Deque<PooledEntry>> kv : idleByKey.entrySet()) {
            PooledEntry tail = kv.getValue().peekLast();
            if (tail != null && (oldest == null || tail.lastUsedMs < oldest.lastUsedMs)) {
                oldest = tail;
                oldestKey = kv.getKey();
            }
        }
        if (oldest != null && oldestKey != null) {
            Deque<PooledEntry> q = idleByKey.get(oldestKey);
            if (q != null) {
                q.removeLast();
                totalIdle--;
                if (q.isEmpty()) idleByKey.remove(oldestKey);
            }
        }
        return oldest;
    }

    private static void closeEntriesAsync(List<PooledEntry> entries) {
        if (entries == null || entries.isEmpty()) return;
        final List<PooledEntry> snapshot = new ArrayList<>(entries);
        try {
            CLEANUP_EXECUTOR.submit(() -> {
                for (PooledEntry e : snapshot) {
                    try { e.closeGracefully(); } catch (Exception ignored) { e.closeImmediate(); }
                }
            });
        } catch (Exception ex) {
            for (PooledEntry e : snapshot) {
                e.closeImmediate();
            }
        }
    }
}
