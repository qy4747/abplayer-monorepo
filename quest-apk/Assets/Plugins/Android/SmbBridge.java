package com.abplayer.xr;

import android.content.Context;
import android.content.SharedPreferences;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.media.MediaDataSource;
import android.media.MediaMetadataRetriever;
import android.net.nsd.NsdManager;
import android.net.nsd.NsdServiceInfo;
import android.os.Build;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyPermanentlyInvalidatedException;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.util.Log;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.NetworkInterface;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.net.UnknownHostException;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.Key;
import java.security.KeyStore;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.Enumeration;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicLong;
import javax.crypto.AEADBadTagException;
import javax.crypto.BadPaddingException;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * Unity JNI bridge for native SMB2/SMB3 LAN video browsing, Keystore AES-256-GCM credential storage,
 * LAN server discovery (Android NsdManager _smb._tcp + bounded /24 port-445 probe), and video/poster
 * thumbnail decoding.
 *
 * Security invariants:
 * - Zero plaintext passwords written to SharedPreferences or logs.
 * - Transient keystore errors surface "transient_error" so callers lock writes instead of wiping secrets.
 * - Background tasks are strictly cancellable; cancel closes active sockets immediately.
 */
public final class SmbBridge {
    private static final String TAG = "SmbBridge";
    private static final String KEYSTORE_PROVIDER = "AndroidKeyStore";
    private static final String SMB_KEY_ALIAS = "com.abplayer.vr.smb.servers.v1";
    private static final String PREFS_NAME = "abplayer_smb_vault_v1";
    private static final String PREFS_KEY_VAULT = "smb_servers_enc";
    private static final String TRANSFORMATION = "AES/GCM/NoPadding";
    private static final int GCM_IV_LENGTH = 12;
    private static final int GCM_TAG_BITS = 128;

    private static final int CONNECT_TIMEOUT_MS = 8_000;
    private static final int READ_TIMEOUT_MS = 15_000;
    private static final int MAX_IMAGE_THUMB_BYTES = 4 * 1024 * 1024;
    private static final long MAX_VIDEO_THUMB_BUDGET_BYTES = 8L * 1024L * 1024L;
    private static final long RESULT_TTL_MS = 60_000L;

    private static final Object KEY_LOCK = new Object();
    private static final AtomicLong NEXT_REQ_ID = new AtomicLong(1L);

    private static final class AsyncOp {
        final long createdAtMs = System.currentTimeMillis();
        final AtomicBoolean cancelled = new AtomicBoolean(false);
        volatile Future<?> future;
        volatile Runnable onCancel;
        volatile String jsonResult;
        volatile byte[] binaryResult;
        volatile boolean done;
    }

    private static final ConcurrentHashMap<Long, AsyncOp> OPS = new ConcurrentHashMap<>();
    private static final ExecutorService WORKER_POOL = new ThreadPoolExecutor(
            4, 6, 30L, TimeUnit.SECONDS,
            new ArrayBlockingQueue<>(64),
            r -> {
                Thread t = new Thread(r, "smb-worker");
                t.setDaemon(true);
                return t;
            });

    private SmbBridge() {}

    // --- Keystore AES-256-GCM encrypted vault ---

    public static boolean saveSmbCredentials(Context context, String plainJson) {
        if (context == null) return false;
        if (plainJson == null || plainJson.trim().isEmpty()) {
            return clearSecret(context);
        }
        for (int attempt = 0; attempt < 2; attempt++) {
            try {
                SecretKey key = getOrCreateSecretKey();
                Cipher cipher = Cipher.getInstance(TRANSFORMATION);
                cipher.init(Cipher.ENCRYPT_MODE, key);
                byte[] iv = cipher.getIV();
                if (iv == null || iv.length != GCM_IV_LENGTH) return false;
                byte[] plainBytes = plainJson.getBytes(StandardCharsets.UTF_8);
                byte[] cipherBytes = cipher.doFinal(plainBytes);

                Cipher verify = Cipher.getInstance(TRANSFORMATION);
                verify.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(GCM_TAG_BITS, iv));
                if (!Arrays.equals(verify.doFinal(cipherBytes), plainBytes)) {
                    Log.w(TAG, "saveSmbCredentials verify mismatch");
                    return false;
                }

                byte[] combined = new byte[GCM_IV_LENGTH + cipherBytes.length];
                System.arraycopy(iv, 0, combined, 0, GCM_IV_LENGTH);
                System.arraycopy(cipherBytes, 0, combined, GCM_IV_LENGTH, cipherBytes.length);
                String encoded = Base64.encodeToString(combined, Base64.NO_WRAP);
                SharedPreferences prefs = context.getApplicationContext()
                        .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
                return prefs.edit().putString(PREFS_KEY_VAULT, encoded).commit()
                        && encoded.equals(prefs.getString(PREFS_KEY_VAULT, null));
            } catch (Exception ex) {
                Log.w(TAG, "saveSmbCredentials failed attempt=" + attempt + " err=" + ex.getClass().getSimpleName());
                if (attempt == 0 && isPermanentKeyInvalidation(ex)) {
                    deleteSecretKey();
                    continue;
                }
                return false;
            }
        }
        return false;
    }

    public static String loadSmbCredentialsStatusJson(Context context) {
        String status = "empty";
        String value = "";
        if (context == null) {
            status = "transient_error";
        } else {
            SharedPreferences prefs = context.getApplicationContext()
                    .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
            String encoded = prefs.getString(PREFS_KEY_VAULT, null);
            if (encoded == null || encoded.isEmpty()) {
                status = "empty";
            } else {
                byte[] combined = null;
                try {
                    combined = Base64.decode(encoded, Base64.NO_WRAP);
                } catch (IllegalArgumentException ex) {
                    clearSecret(context);
                    status = "corrupt";
                }
                if (combined != null) {
                    if (combined.length <= GCM_IV_LENGTH + 16) {
                        clearSecret(context);
                        status = "corrupt";
                    } else {
                        byte[] iv = Arrays.copyOfRange(combined, 0, GCM_IV_LENGTH);
                        byte[] ct = Arrays.copyOfRange(combined, GCM_IV_LENGTH, combined.length);
                        status = "transient_error";
                        for (int attempt = 0; attempt < 2; attempt++) {
                            try {
                                SecretKey key = loadExistingSecretKey();
                                if (key != null) {
                                    Cipher cipher = Cipher.getInstance(TRANSFORMATION);
                                    cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(GCM_TAG_BITS, iv));
                                    value = new String(cipher.doFinal(ct), StandardCharsets.UTF_8);
                                    status = "ok";
                                    break;
                                }
                            } catch (Exception ex) {
                                if (isPermanentKeyInvalidation(ex)) {
                                    clearSecret(context);
                                    deleteSecretKey();
                                    status = "corrupt";
                                    break;
                                }
                                if (isPermanentCipherCorruption(ex)) {
                                    clearSecret(context);
                                    status = "corrupt";
                                    break;
                                }
                                Log.w(TAG, "loadSmbCredentials transient err=" + ex.getClass().getSimpleName());
                            }
                            if (attempt == 0) {
                                try { Thread.sleep(60L); } catch (InterruptedException ie) { Thread.currentThread().interrupt(); }
                            }
                        }
                    }
                }
            }
        }
        try {
            JSONObject obj = new JSONObject();
            obj.put("status", status);
            obj.put("json", value);
            return obj.toString();
        } catch (Exception ignored) {
            return "{\"status\":\"transient_error\",\"json\":\"\"}";
        }
    }

    private static boolean clearSecret(Context context) {
        if (context == null) return false;
        SharedPreferences prefs = context.getApplicationContext()
                .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        return prefs.edit().remove(PREFS_KEY_VAULT).commit();
    }

    private static SecretKey getOrCreateSecretKey() throws Exception {
        synchronized (KEY_LOCK) {
            SecretKey existing = loadExistingSecretKey();
            if (existing != null) return existing;
            KeyGenerator gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE_PROVIDER);
            KeyGenParameterSpec spec = new KeyGenParameterSpec.Builder(
                    SMB_KEY_ALIAS,
                    KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .setKeySize(256)
                    .build();
            gen.init(spec);
            return gen.generateKey();
        }
    }

    private static SecretKey loadExistingSecretKey() throws Exception {
        synchronized (KEY_LOCK) {
            KeyStore ks = KeyStore.getInstance(KEYSTORE_PROVIDER);
            ks.load(null);
            Key key = ks.getKey(SMB_KEY_ALIAS, null);
            return key instanceof SecretKey ? (SecretKey) key : null;
        }
    }

    private static void deleteSecretKey() {
        synchronized (KEY_LOCK) {
            try {
                KeyStore ks = KeyStore.getInstance(KEYSTORE_PROVIDER);
                ks.load(null);
                if (ks.containsAlias(SMB_KEY_ALIAS)) ks.deleteEntry(SMB_KEY_ALIAS);
            } catch (Exception ignored) {
            }
        }
    }

    private static boolean isPermanentKeyInvalidation(Throwable ex) {
        for (Throwable cur = ex; cur != null; cur = cur.getCause()) {
            if (cur instanceof KeyPermanentlyInvalidatedException) return true;
        }
        return false;
    }

    private static boolean isPermanentCipherCorruption(Throwable ex) {
        for (Throwable cur = ex; cur != null; cur = cur.getCause()) {
            if (cur instanceof AEADBadTagException || cur instanceof BadPaddingException) return true;
        }
        return false;
    }

    // --- Runtime credential registration (never serialized into playback JSON or URIs) ---

    public static void registerRuntimeServer(String serverId, String host, int port, String authMode,
            String domain, String username, String password) {
        SmbConnectionPool.getInstance().registerServer(serverId, host, port, authMode, domain, username, password);
    }

    public static void unregisterRuntimeServer(String serverId) {
        SmbConnectionPool.getInstance().unregisterServer(serverId);
    }

    public static void evictServerPool(String serverId) {
        SmbConnectionPool.getInstance().evictServer(serverId);
    }

    public static void closeAllConnections() {
        SmbConnectionPool.getInstance().closeAll();
    }

    public static void clearAllRuntimeServers() {
        SmbConnectionPool.getInstance().clearRegistryAndPool();
    }

    // --- Async operation lifecycle ---

    public static String pollJsonResult(long reqId) {
        AsyncOp op = OPS.get(reqId);
        if (op == null) return "{\"ok\":false,\"error\":\"请求已过期\"}";
        if (!op.done) return null;
        OPS.remove(reqId);
        return op.jsonResult != null ? op.jsonResult : "{\"ok\":false,\"error\":\"空响应\"}";
    }

    public static byte[] pollBinaryResult(long reqId) {
        AsyncOp op = OPS.get(reqId);
        if (op == null) return new byte[0];
        if (!op.done) return null;
        OPS.remove(reqId);
        return op.binaryResult != null ? op.binaryResult : new byte[0];
    }

    public static void cancelRequest(long reqId) {
        AsyncOp op = OPS.remove(reqId);
        if (op == null) return;
        op.cancelled.set(true);
        Runnable cb = op.onCancel;
        if (cb != null) {
            try { cb.run(); } catch (Exception ignored) {}
        }
        Future<?> f = op.future;
        if (f != null) f.cancel(true);
    }

    private static void sweepStaleOps() {
        long now = System.currentTimeMillis();
        for (Map.Entry<Long, AsyncOp> kv : OPS.entrySet()) {
            AsyncOp op = kv.getValue();
            if (op.done && now - op.createdAtMs > RESULT_TTL_MS) {
                OPS.remove(kv.getKey());
            }
        }
    }

    private static long submitJsonOp(final JsonTask task) {
        sweepStaleOps();
        final long id = NEXT_REQ_ID.getAndIncrement();
        final AsyncOp op = new AsyncOp();
        OPS.put(id, op);
        try {
            op.future = WORKER_POOL.submit(() -> {
                try {
                    if (op.cancelled.get()) {
                        op.jsonResult = errorJson("操作已取消");
                    } else {
                        op.jsonResult = task.run(op);
                    }
                } catch (Exception ex) {
                    op.jsonResult = errorJson(classifySafeError(ex), classifyErrorKind(ex));
                } finally {
                    op.done = true;
                }
            });
        } catch (Exception ex) {
            op.jsonResult = errorJson("SMB 任务队列繁忙，请稍后重试");
            op.done = true;
        }
        return id;
    }

    private interface JsonTask {
        String run(AsyncOp op) throws Exception;
    }

    // --- Probe, Share List, Directory List ---

    public static long startProbeServer(String host, int port, String authMode,
            String domain, String username, String password, String defaultShare) {
        final boolean guest = authMode == null || authMode.trim().isEmpty()
                || "guest".equalsIgnoreCase(authMode.trim())
                || "anonymous".equalsIgnoreCase(authMode.trim());
        final String cleanHost = host == null ? "" : host.trim();
        final int cleanPort = port > 0 ? port : SmbProtocol.DEFAULT_PORT;
        final String cleanShare = defaultShare == null ? "" : defaultShare.trim();
        return submitJsonOp(op -> {
            SmbProtocol.CancelHandle cancelHandle = new SmbProtocol.CancelHandle();
            op.onCancel = cancelHandle::cancel;
            try (SmbProtocol.Session session = new SmbProtocol.Session(
                    cleanHost, cleanPort, CONNECT_TIMEOUT_MS, READ_TIMEOUT_MS, cancelHandle)) {
                cancelHandle.attach(session);
                session.negotiate();
                session.authenticate(domain, username, password, guest);
                int shareCount = 0;
                boolean shareEnumRestricted = false;
                if (!cleanShare.isEmpty()) {
                    SmbProtocol.TreeHandle tree = session.treeConnect(cleanShare);
                    session.treeDisconnect(tree);
                    shareCount = 1;
                } else {
                    try {
                        List<SmbProtocol.ShareInfo> shares = session.listShares();
                        for (SmbProtocol.ShareInfo s : shares) {
                            if (s.isDiskShare()) shareCount++;
                        }
                    } catch (SmbProtocol.SmbException ex) {
                        if (ex.kind == SmbProtocol.ErrorKind.ACCESS_DENIED
                                || ex.kind == SmbProtocol.ErrorKind.BAD_SHARE
                                || ex.kind == SmbProtocol.ErrorKind.NOT_FOUND) {
                            shareEnumRestricted = true;
                        } else {
                            throw ex;
                        }
                    }
                }
                session.logoffQuietly();
                JSONObject out = new JSONObject();
                out.put("ok", true);
                out.put("dialect", formatDialect(session.getDialect()));
                out.put("shareCount", shareCount);
                out.put("shareEnumRestricted", shareEnumRestricted);
                return out.toString();
            } finally {
                op.onCancel = null;
            }
        });
    }

    public static long startListShares(String serverId) {
        return submitJsonOp(op -> {
            SmbConnectionPool pool = SmbConnectionPool.getInstance();
            SmbConnectionPool.ServerConfig cfg = pool.getRegisteredServer(serverId);
            if (cfg == null) return errorJson("SMB 服务器未注册或凭据未解锁");
            SmbProtocol.CancelHandle cancelHandle = new SmbProtocol.CancelHandle();
            op.onCancel = cancelHandle::cancel;
            SmbConnectionPool.Lease lease = pool.acquire(cfg, null, CONNECT_TIMEOUT_MS, READ_TIMEOUT_MS, cancelHandle);
            boolean ok = false;
            try {
                op.onCancel = lease::abortNow;
                if (op.cancelled.get()) {
                    lease.abortNow();
                    return errorJson("操作已取消");
                }
                List<SmbProtocol.ShareInfo> shares;
                try {
                    shares = lease.session.listShares();
                } catch (SmbProtocol.SmbException ex) {
                    if (ex.kind == SmbProtocol.ErrorKind.ACCESS_DENIED
                            || ex.kind == SmbProtocol.ErrorKind.BAD_SHARE
                            || ex.kind == SmbProtocol.ErrorKind.NOT_FOUND) {
                        // Discard lease (ok remains false) so any partial IPC$/cleanup state never re-enters idle pool.
                        return errorJson(classifySafeError(ex), "SHARE_ENUM_RESTRICTED");
                    }
                    throw ex;
                }
                JSONArray arr = new JSONArray();
                for (SmbProtocol.ShareInfo s : shares) {
                    if (!s.isDiskShare()) continue;
                    JSONObject item = new JSONObject();
                    item.put("name", s.name);
                    item.put("remark", s.remark != null ? s.remark : "");
                    arr.put(item);
                }
                ok = true;
                JSONObject out = new JSONObject();
                out.put("ok", true);
                out.put("dialect", formatDialect(lease.session.getDialect()));
                out.put("shares", arr);
                return out.toString();
            } finally {
                op.onCancel = null;
                if (ok) lease.releaseHealthy();
                else lease.discard();
            }
        });
    }

    public static long startListDirectory(String serverId, String share, String relativePath, int maxEntries) {
        return submitJsonOp(op -> {
            SmbConnectionPool pool = SmbConnectionPool.getInstance();
            SmbConnectionPool.ServerConfig cfg = pool.getRegisteredServer(serverId);
            if (cfg == null) return errorJson("SMB 服务器未注册或凭据未解锁");
            String safeShare = SmbProtocol.validateShareName(share);
            IOException lastErr = null;
            for (int attempt = 0; attempt < 2; attempt++) {
                if (op.cancelled.get()) return errorJson("操作已取消");
                SmbProtocol.CancelHandle cancelHandle = new SmbProtocol.CancelHandle();
                op.onCancel = cancelHandle::cancel;
                SmbConnectionPool.Lease lease = null;
                boolean ok = false;
                try {
                    lease = pool.acquire(cfg, safeShare, CONNECT_TIMEOUT_MS, READ_TIMEOUT_MS, cancelHandle);
                    final SmbConnectionPool.Lease activeLease = lease;
                    op.onCancel = activeLease::abortNow;
                    if (op.cancelled.get()) {
                        activeLease.abortNow();
                        return errorJson("操作已取消");
                    }
                    SmbProtocol.DirectoryListResult res = lease.session.listDirectoryResult(
                            lease.tree, relativePath, maxEntries > 0 ? maxEntries : 2000);
                    JSONArray arr = new JSONArray();
                    for (SmbProtocol.DirEntry e : res.entries) {
                        JSONObject item = new JSONObject();
                        item.put("name", e.name);
                        item.put("isDir", e.isDirectory);
                        item.put("size", e.sizeBytes);
                        item.put("modifiedMs", e.modifiedUtcMs);
                        arr.put(item);
                    }
                    ok = true;
                    JSONObject out = new JSONObject();
                    out.put("ok", true);
                    out.put("truncated", res.truncated);
                    out.put("entries", arr);
                    return out.toString();
                } catch (IOException ex) {
                    lastErr = ex;
                    if (ex instanceof SmbProtocol.SmbException && !((SmbProtocol.SmbException) ex).isRetryable()) {
                        throw ex;
                    }
                } finally {
                    op.onCancel = null;
                    if (lease != null) {
                        if (ok) lease.releaseHealthy();
                        else lease.discard();
                    }
                }
            }
            throw lastErr != null ? lastErr : new IOException("SMB listDirectory failed");
        });
    }

    // --- LAN Discovery (NsdManager _smb._tcp + bounded /24 port 445 probe) ---

    public static long startDiscoverLan(Context context) {
        final Context appCtx = context != null ? context.getApplicationContext() : null;
        return submitJsonOp(op -> {
            Map<String, JSONObject> found = Collections.synchronizedMap(new LinkedHashMap<>());
            final List<Runnable> cancelHooks = Collections.synchronizedList(new ArrayList<>());
            op.onCancel = () -> {
                for (Runnable r : cancelHooks) {
                    try { r.run(); } catch (Exception ignored) {}
                }
            };

            // 1) Android NsdManager (_smb._tcp.) discovery (Synology Bonjour, macOS, Samba Avahi)
            NsdManager nsd = null;
            NsdManager.DiscoveryListener listener = null;
            ExecutorService scanPool = null;
            try {
                if (appCtx != null && !op.cancelled.get()) {
                    try {
                        nsd = (NsdManager) appCtx.getSystemService(Context.NSD_SERVICE);
                        if (nsd != null) {
                            final NsdManager nsdRef = nsd;
                            listener = new NsdManager.DiscoveryListener() {
                                @Override public void onDiscoveryStarted(String regType) {}
                                @Override public void onDiscoveryStopped(String serviceType) {}
                                @Override public void onStartDiscoveryFailed(String serviceType, int errorCode) {}
                                @Override public void onStopDiscoveryFailed(String serviceType, int errorCode) {}
                                @Override public void onServiceLost(NsdServiceInfo serviceInfo) {}
                                @Override public void onServiceFound(NsdServiceInfo serviceInfo) {
                                    if (op.cancelled.get()) return;
                                    try {
                                        resolveNsdServiceCompat(nsdRef, serviceInfo, found);
                                    } catch (Exception ignored) {}
                                }
                            };
                            nsd.discoverServices("_smb._tcp.", NsdManager.PROTOCOL_DNS_SD, listener);
                        }
                    } catch (Exception ignored) {
                        nsd = null;
                        listener = null;
                    }
                }

                // 2) Parallel bounded /24 LAN TCP:445 scan + SMB2/NTLM hostname probe
                String localIpv4 = findPrimaryLanIpv4();
                if (localIpv4 != null && !op.cancelled.get()) {
                    int lastDot = localIpv4.lastIndexOf('.');
                    if (lastDot > 0) {
                        String prefix = localIpv4.substring(0, lastDot + 1);
                        scanPool = Executors.newFixedThreadPool(16);
                        final ExecutorService poolRef = scanPool;
                        cancelHooks.add(poolRef::shutdownNow);
                        CountDownLatch latch = new CountDownLatch(254);
                        int submitted = 0;
                        for (int hostNum = 1; hostNum <= 254; hostNum++) {
                            if (op.cancelled.get()) break;
                            final String ip = prefix + hostNum;
                            if (ip.equals(localIpv4)) {
                                submitted++;
                                latch.countDown();
                                continue;
                            }
                            try {
                                scanPool.submit(() -> {
                                    try {
                                        if (op.cancelled.get()) return;
                                        if (!isTcpPortOpen(ip, SmbProtocol.DEFAULT_PORT, 220)) return;
                                        String displayName = ip;
                                        String dialectStr = "";
                                        try (SmbProtocol.Session probe = new SmbProtocol.Session(
                                                ip, SmbProtocol.DEFAULT_PORT, 800, 1200)) {
                                            SmbProtocol.ProbeInfo info = probe.probeNegotiateAndChallenge();
                                            dialectStr = formatDialect(info.dialect);
                                            if (!info.netbiosName.isEmpty()) displayName = info.netbiosName;
                                            else if (!info.dnsName.isEmpty()) displayName = info.dnsName;
                                        } catch (IOException ignored) {
                                        }
                                        putDiscoveredHost(found, ip, SmbProtocol.DEFAULT_PORT, displayName,
                                                dialectStr.isEmpty() ? "LAN" : dialectStr);
                                    } finally {
                                        latch.countDown();
                                    }
                                });
                                submitted++;
                            } catch (java.util.concurrent.RejectedExecutionException rejected) {
                                break;
                            }
                        }
                        for (int rem = submitted; rem < 254; rem++) latch.countDown();
                        try {
                            latch.await(4500L, TimeUnit.MILLISECONDS);
                        } catch (InterruptedException ie) {
                            Thread.currentThread().interrupt();
                        }
                    }
                } else if (!op.cancelled.get()) {
                    // Allow NsdManager brief window when local IPv4 couldn't be enumerated.
                    try { Thread.sleep(1500L); } catch (InterruptedException ie) { Thread.currentThread().interrupt(); }
                }
            } finally {
                op.onCancel = null;
                if (scanPool != null) {
                    try { scanPool.shutdownNow(); } catch (Exception ignored) {}
                }
                if (nsd != null && listener != null) {
                    try { nsd.stopServiceDiscovery(listener); } catch (Exception ignored) {}
                }
            }

            JSONArray arr = new JSONArray();
            synchronized (found) {
                for (JSONObject item : found.values()) arr.put(item);
            }
            JSONObject out = new JSONObject();
            out.put("ok", true);
            out.put("servers", arr);
            return out.toString();
        });
    }

    @SuppressWarnings("deprecation")
    private static void resolveNsdServiceCompat(NsdManager nsdRef, NsdServiceInfo serviceInfo, Map<String, JSONObject> found) {
        nsdRef.resolveService(serviceInfo, new NsdManager.ResolveListener() {
            @Override public void onResolveFailed(NsdServiceInfo info, int err) {}
            @Override public void onServiceResolved(NsdServiceInfo info) {
                InetAddress addr = info.getHost();
                if (addr == null) return;
                String host = addr.getHostAddress();
                if (host == null || host.isEmpty()) return;
                int port = info.getPort() > 0 ? info.getPort() : SmbProtocol.DEFAULT_PORT;
                String name = info.getServiceName() != null ? info.getServiceName().trim() : host;
                putDiscoveredHost(found, host, port, name, "mDNS");
            }
        });
    }

    private static void putDiscoveredHost(Map<String, JSONObject> found, String host, int port, String name, String tag) {
        String key = host.toLowerCase(Locale.ROOT) + ":" + port;
        try {
            JSONObject obj = new JSONObject();
            obj.put("host", host);
            obj.put("port", port);
            obj.put("name", (name == null || name.isEmpty()) ? host : name);
            obj.put("tag", tag == null ? "" : tag);
            found.putIfAbsent(key, obj);
        } catch (Exception ignored) {
        }
    }

    private static boolean isTcpPortOpen(String host, int port, int timeoutMs) {
        try (Socket s = new Socket()) {
            s.connect(new InetSocketAddress(host, port), timeoutMs);
            return true;
        } catch (IOException ignored) {
            return false;
        }
    }

    private static String findPrimaryLanIpv4() {
        try {
            Enumeration<NetworkInterface> ifaces = NetworkInterface.getNetworkInterfaces();
            while (ifaces != null && ifaces.hasMoreElements()) {
                NetworkInterface nif = ifaces.nextElement();
                if (!nif.isUp() || nif.isLoopback() || nif.isVirtual()) continue;
                Enumeration<InetAddress> addrs = nif.getInetAddresses();
                while (addrs.hasMoreElements()) {
                    InetAddress addr = addrs.nextElement();
                    if (addr instanceof Inet4Address && addr.isSiteLocalAddress() && !addr.isLoopbackAddress()) {
                        return addr.getHostAddress();
                    }
                }
            }
        } catch (Exception ignored) {
        }
        return null;
    }

    // --- SMB Thumbnail Decoding (sidecar poster image OR MediaMetadataRetriever video frame) ---

    public static long startDecodeThumbnail(String serverId, String share, String relativePath,
            boolean isImage, int maxEdge) {
        sweepStaleOps();
        final long id = NEXT_REQ_ID.getAndIncrement();
        final AsyncOp op = new AsyncOp();
        OPS.put(id, op);
        final int edge = Math.max(64, Math.min(512, maxEdge));
        try {
            op.future = WORKER_POOL.submit(() -> {
                try {
                    if (!op.cancelled.get()) {
                        op.binaryResult = isImage
                                ? decodeImageThumbnail(op, serverId, share, relativePath, edge)
                                : decodeVideoThumbnail(op, serverId, share, relativePath, edge);
                    }
                } catch (Exception ex) {
                    Log.w(TAG, "SMB thumbnail decode failed err=" + ex.getClass().getSimpleName());
                    op.binaryResult = new byte[0];
                } finally {
                    op.done = true;
                }
            });
        } catch (Exception ex) {
            op.binaryResult = new byte[0];
            op.done = true;
        }
        return id;
    }

    private static byte[] decodeImageThumbnail(AsyncOp op, String serverId, String share,
            String relativePath, int maxEdge) throws IOException {
        SmbConnectionPool pool = SmbConnectionPool.getInstance();
        SmbConnectionPool.ServerConfig cfg = pool.getRegisteredServer(serverId);
        if (cfg == null) return new byte[0];
        SmbProtocol.CancelHandle cancelHandle = new SmbProtocol.CancelHandle();
        op.onCancel = cancelHandle::cancel;
        SmbConnectionPool.Lease lease = pool.acquire(cfg, SmbProtocol.validateShareName(share),
                CONNECT_TIMEOUT_MS, READ_TIMEOUT_MS, cancelHandle);
        op.onCancel = lease::abortNow;
        boolean ok = false;
        SmbProtocol.FileHandle file = null;
        try {
            if (op.cancelled.get()) {
                lease.abortNow();
                return new byte[0];
            }
            file = lease.session.openFileReadOnly(lease.tree, relativePath);
            if (file.fileSize <= 0 || file.fileSize > MAX_IMAGE_THUMB_BYTES) {
                ok = true;
                return new byte[0];
            }
            ByteArrayOutputStream out = new ByteArrayOutputStream((int) file.fileSize);
            byte[] buf = new byte[65536];
            long pos = 0L;
            while (pos < file.fileSize && !op.cancelled.get()) {
                int toRead = (int) Math.min(buf.length, file.fileSize - pos);
                int n = lease.session.readFile(lease.tree, file, pos, buf, 0, toRead);
                if (n <= 0) break;
                out.write(buf, 0, n);
                pos += n;
            }
            lease.session.closeFileQuietly(lease.tree, file);
            file = null;
            ok = true;
            if (op.cancelled.get()) return new byte[0];
            return decodeCompressedBytesToRgbaPacket(out.toByteArray(), maxEdge);
        } finally {
            op.onCancel = null;
            if (file != null) lease.session.closeFileQuietly(lease.tree, file);
            if (ok) lease.releaseHealthy();
            else lease.discard();
        }
    }

    private static byte[] decodeVideoThumbnail(AsyncOp op, String serverId, String share,
            String relativePath, int maxEdge) throws IOException {
        if (Build.VERSION.SDK_INT < 27) return new byte[0];
        SmbConnectionPool pool = SmbConnectionPool.getInstance();
        SmbConnectionPool.ServerConfig cfg = pool.getRegisteredServer(serverId);
        if (cfg == null) return new byte[0];
        SmbProtocol.CancelHandle cancelHandle = new SmbProtocol.CancelHandle();
        op.onCancel = cancelHandle::cancel;
        final SmbConnectionPool.Lease lease = pool.acquire(cfg, SmbProtocol.validateShareName(share),
                CONNECT_TIMEOUT_MS, READ_TIMEOUT_MS, cancelHandle);
        op.onCancel = lease::abortNow;
        if (op.cancelled.get()) {
            op.onCancel = null;
            lease.abortNow();
            return new byte[0];
        }
        final SmbProtocol.FileHandle file;
        try {
            file = lease.session.openFileReadOnly(lease.tree, relativePath);
        } catch (IOException ex) {
            op.onCancel = null;
            lease.discard();
            throw ex;
        }
        MediaMetadataRetriever retriever = null;
        Bitmap frame = null;
        boolean healthy = false;
        try {
            retriever = new MediaMetadataRetriever();
            final long[] bytesReadBudget = new long[] { 0L };
            final byte[] blockCache = new byte[131072];
            final long[] cacheStart = new long[] { -1L };
            final int[] cacheLen = new int[] { 0 };

            retriever.setDataSource(new MediaDataSource() {
                @Override
                public long getSize() {
                    return file.fileSize;
                }

                @Override
                public int readAt(long position, byte[] buffer, int offset, int size) throws IOException {
                    if (op.cancelled.get()) throw new IOException("Thumbnail cancelled");
                    if (position < 0L || position >= file.fileSize) return -1;
                    if (size <= 0) return 0;
                    if (cacheStart[0] >= 0L && position >= cacheStart[0] && position < cacheStart[0] + cacheLen[0]) {
                        int rel = (int) (position - cacheStart[0]);
                        int copy = Math.min(size, cacheLen[0] - rel);
                        System.arraycopy(blockCache, rel, buffer, offset, copy);
                        return copy;
                    }
                    if (bytesReadBudget[0] >= MAX_VIDEO_THUMB_BUDGET_BYTES) {
                        throw new IOException("Thumbnail read budget exceeded");
                    }
                    int want = (int) Math.min(blockCache.length, file.fileSize - position);
                    int n = lease.session.readFile(lease.tree, file, position, blockCache, 0, want);
                    if (n <= 0) return -1;
                    bytesReadBudget[0] += n;
                    cacheStart[0] = position;
                    cacheLen[0] = n;
                    int copy = Math.min(size, n);
                    System.arraycopy(blockCache, 0, buffer, offset, copy);
                    return copy;
                }

                @Override
                public void close() {}
            });

            byte[] art = retriever.getEmbeddedPicture();
            if (art != null && art.length > 0 && !op.cancelled.get()) {
                byte[] pkt = decodeCompressedBytesToRgbaPacket(art, maxEdge);
                if (pkt.length > 0) {
                    healthy = true;
                    return pkt;
                }
            }
            if (!op.cancelled.get()) {
                frame = retriever.getScaledFrameAtTime(0L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, maxEdge, maxEdge);
                if (frame != null) {
                    healthy = true;
                    return bitmapToUnityRgbaPacket(frame, maxEdge);
                }
            }
            healthy = !op.cancelled.get();
            return new byte[0];
        } finally {
            op.onCancel = null;
            if (frame != null) frame.recycle();
            if (retriever != null) {
                try { retriever.release(); } catch (Exception ignored) {}
            }
            lease.session.closeFileQuietly(lease.tree, file);
            if (healthy) lease.releaseHealthy();
            else lease.discard();
        }
    }

    private static byte[] decodeCompressedBytesToRgbaPacket(byte[] raw, int maxEdge) {
        if (raw == null || raw.length == 0) return new byte[0];
        BitmapFactory.Options bounds = new BitmapFactory.Options();
        bounds.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(raw, 0, raw.length, bounds);
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return new byte[0];
        int sample = 1;
        while ((bounds.outWidth / sample) > maxEdge * 2 || (bounds.outHeight / sample) > maxEdge * 2) {
            sample *= 2;
        }
        BitmapFactory.Options opts = new BitmapFactory.Options();
        opts.inSampleSize = sample;
        opts.inPreferredConfig = Bitmap.Config.ARGB_8888;
        Bitmap bmp = BitmapFactory.decodeByteArray(raw, 0, raw.length, opts);
        if (bmp == null) return new byte[0];
        try {
            return bitmapToUnityRgbaPacket(bmp, maxEdge);
        } finally {
            bmp.recycle();
        }
    }

    /**
     * Encodes a Bitmap as [width(4B LE), height(4B LE), 0(4B LE), bottom-up RGBA32 bytes]
     * so Unity Texture2D.LoadRawTextureData displays it upright with zero extra flip allocation.
     */
    private static byte[] bitmapToUnityRgbaPacket(Bitmap src, int maxEdge) {
        Bitmap bmp = src;
        boolean scaled = false;
        int w = src.getWidth();
        int h = src.getHeight();
        if (w <= 0 || h <= 0) return new byte[0];
        if (w > maxEdge || h > maxEdge) {
            float scale = Math.min((float) maxEdge / w, (float) maxEdge / h);
            int nw = Math.max(1, Math.round(w * scale));
            int nh = Math.max(1, Math.round(h * scale));
            bmp = Bitmap.createScaledBitmap(src, nw, nh, true);
            scaled = bmp != src;
            w = nw;
            h = nh;
        }
        Bitmap rgba = bmp.getConfig() == Bitmap.Config.ARGB_8888 ? bmp : bmp.copy(Bitmap.Config.ARGB_8888, false);
        try {
            if (rgba == null) return new byte[0];
            int rowBytes = w * 4;
            byte[] topDown = new byte[rowBytes * h];
            rgba.copyPixelsToBuffer(ByteBuffer.wrap(topDown));
            byte[] packet = new byte[12 + topDown.length];
            SmbProtocol.putU32(packet, 0, w);
            SmbProtocol.putU32(packet, 4, h);
            SmbProtocol.putU32(packet, 8, 0);
            for (int row = 0; row < h; row++) {
                int srcOff = (h - 1 - row) * rowBytes;
                int dstOff = 12 + row * rowBytes;
                System.arraycopy(topDown, srcOff, packet, dstOff, rowBytes);
            }
            return packet;
        } finally {
            if (rgba != null && rgba != bmp) rgba.recycle();
            if (scaled) bmp.recycle();
        }
    }

    static String formatDialect(int dialect) {
        switch (dialect) {
            case SmbProtocol.DIALECT_311: return "SMB 3.1.1";
            case SmbProtocol.DIALECT_302: return "SMB 3.0.2";
            case SmbProtocol.DIALECT_300: return "SMB 3.0";
            case SmbProtocol.DIALECT_210: return "SMB 2.1";
            case SmbProtocol.DIALECT_202: return "SMB 2.0.2";
            default: return "SMB2";
        }
    }

    static String classifySafeError(Throwable ex) {
        if (ex instanceof SmbProtocol.SmbException) {
            SmbProtocol.SmbException se = (SmbProtocol.SmbException) ex;
            switch (se.kind) {
                case AUTH: return "SMB 认证失败，请检查用户名、密码或域设置";
                case ACCESS_DENIED: return "无权访问该 SMB 共享或目录";
                case NOT_FOUND: return "SMB 路径或文件不存在";
                case BAD_SHARE: return "SMB 共享名不存在，请检查共享名称";
                case UNSUPPORTED_ENCRYPTION: return "服务器要求不兼容的 SMB 加密算法，建议开启 SMB 3.1.1 或关闭强制加密";
                case INVALID_PATH: return "SMB 路径包含非法字符，已拒绝访问";
                case TRANSIENT_SESSION: return "SMB 会话已断开，请重试";
                case CANCELLED: return "操作已取消";
                default: return "SMB 协议通信异常";
            }
        }
        for (Throwable t = ex; t != null; t = t.getCause()) {
            if (t instanceof UnknownHostException) return "无法解析 SMB 服务器主机名，请改用局域网 IP";
            if (t instanceof SocketTimeoutException) return "连接 SMB 服务器超时，请检查局域网与 445 端口";
        }
        return "连接 SMB 服务器失败，请检查网络、IP 与 445 端口";
    }

    static String classifyErrorKind(Throwable ex) {
        if (ex instanceof SmbProtocol.SmbException) {
            return ((SmbProtocol.SmbException) ex).kind.name();
        }
        return "NETWORK";
    }

    private static String errorJson(String message) {
        return errorJson(message, "ERROR");
    }

    private static String errorJson(String message, String errorKind) {
        try {
            JSONObject obj = new JSONObject();
            obj.put("ok", false);
            obj.put("error", message == null ? "SMB 操作失败" : message);
            obj.put("errorKind", errorKind == null ? "ERROR" : errorKind);
            return obj.toString();
        } catch (Exception ignored) {
            return "{\"ok\":false,\"error\":\"SMB 操作失败\",\"errorKind\":\"ERROR\"}";
        }
    }
}
