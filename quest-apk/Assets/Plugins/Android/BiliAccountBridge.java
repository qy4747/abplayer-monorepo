package com.abplayer.xr;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyPermanentlyInvalidatedException;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.util.Log;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.CookieHandler;
import java.net.HttpURLConnection;
import java.net.URI;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.Key;
import java.security.KeyStore;
import java.util.Arrays;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Future;
import java.util.concurrent.RejectedExecutionException;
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
 * Android Keystore AES-256-GCM encrypted persistence for Bilibili and AVM credentials,
 * plus an async HTTPS helper that preserves every Set-Cookie header individually
 * (UnityWebRequest merges duplicate response headers with commas, breaking RFC 6265 Expires dates).
 *
 * Security invariants:
 * - Zero plaintext cookies written to disk or SharedPreferences.
 * - Never logs qrcode_key, auth_code, access_key, access_token, refresh_token, SESSDATA, bili_jct, DedeUserID, Cookie, or Authorization.
 * - Enforces HTTPS for real *.bilibili.com hosts.
 */
public final class BiliAccountBridge {
    private static final String TAG = "BiliAccountBridge";
    private static final String KEYSTORE_PROVIDER = "AndroidKeyStore";
    private static final String COOKIE_ALIAS = "com.abplayer.xr.bili.cookies.v1";
    private static final String AVM_ALIAS = "com.abplayer.vr.avm.token.v1";
    private static final String EXT_SOURCE_ALIAS = "com.abplayer.vr.ext.source.v1";
    private static final String CLOUD_DRIVES_ALIAS = "com.abplayer.vr.cloud.drives.v1";
    private static final String EMBY_SERVERS_ALIAS = "com.abplayer.vr.emby.servers.v1";
    private static final String PREFS_NAME = "abplayer_bili_account_v1";
    private static final String PREFS_KEY_JAR = "cookie_jar_enc";
    private static final String PREFS_KEY_AVM = "avm_token_enc";
    private static final String PREFS_KEY_EXT_SOURCE = "ext_source_enc";
    private static final String PREFS_KEY_CLOUD_DRIVES = "cloud_drives_enc";
    private static final String PREFS_KEY_EMBY_SERVERS = "emby_servers_enc";
    private static final String TRANSFORMATION = "AES/GCM/NoPadding";
    private static final int GCM_IV_LENGTH = 12;
    private static final int GCM_TAG_BITS = 128;
    private static final int CONNECT_TIMEOUT_MS = 8000;
    private static final int READ_TIMEOUT_MS = 10000;
    private static final int MAX_BODY_BYTES = 2 * 1024 * 1024;
    private static final int MAX_BINARY_BODY_BYTES = 4 * 1024 * 1024;

    private static final Object KEY_LOCK = new Object();
    private static final AtomicLong NEXT_REQ_ID = new AtomicLong(1L);
    private static final AtomicBoolean WARNED_COOKIE_HANDLER = new AtomicBoolean(false);
    private static final long RESULT_TTL_MS = 60_000L;
    private static final class RequestState {
        final long createdAtMs;
        final AtomicBoolean cancelled = new AtomicBoolean(false);
        volatile Future<?> future;
        volatile HttpURLConnection activeConn;
        volatile String resultJson;
        volatile boolean done;
        RequestState(long createdAtMs) { this.createdAtMs = createdAtMs; }
    }
    private static final ConcurrentHashMap<Long, RequestState> REQUESTS = new ConcurrentHashMap<>();
    private static final ExecutorService HTTP_POOL = new ThreadPoolExecutor(
            6, 6, 30L, TimeUnit.SECONDS,
            new ArrayBlockingQueue<>(64),
            r -> {
                Thread t = new Thread(r, "bili-http");
                t.setDaemon(true);
                return t;
            });

    private BiliAccountBridge() {}

    public static boolean saveCookieJarJson(Context context, String plainJson) {
        return saveSecret(context, PREFS_KEY_JAR, COOKIE_ALIAS, plainJson);
    }

    public static String loadCookieJarJson(Context context) {
        SecretLoadResult res = loadSecretWithStatus(context, PREFS_KEY_JAR, COOKIE_ALIAS);
        return "ok".equals(res.status) ? res.value : "";
    }

    /**
     * Loads the encrypted cookie jar with an explicit status ("ok", "empty", "transient_error", "corrupt")
     * so callers never overwrite an unread valid vault with guest visitor cookies after a transient keystore glitch.
     */
    public static String loadCookieJarStatusJson(Context context) {
        return loadSecretStatusJson(context, PREFS_KEY_JAR, COOKIE_ALIAS);
    }

    private static String loadSecretStatusJson(Context context, String entry, String alias) {
        SecretLoadResult res = loadSecretWithStatus(context, entry, alias);
        JSONObject out = new JSONObject();
        try {
            out.put("status", res.status);
            out.put("json", res.value != null ? res.value : "");
            return out.toString();
        } catch (Exception ignored) {
            return "{\"status\":\"transient_error\",\"json\":\"\"}";
        }
    }

    public static boolean clearCookieJar(Context context) {
        return clearSecret(context, PREFS_KEY_JAR);
    }

    // Origin and token are stored in one authenticated envelope. No mutable
    // preference outside this envelope can redirect the token to another host.
    public static boolean saveAvmCredential(Context context, String credential) {
        return saveSecret(context, PREFS_KEY_AVM, AVM_ALIAS, credential);
    }

    public static String loadAvmCredential(Context context) {
        SecretLoadResult res = loadSecretWithStatus(context, PREFS_KEY_AVM, AVM_ALIAS);
        return "ok".equals(res.status) ? res.value : "";
    }

    public static boolean saveExternalSourceCredential(Context context, String credential) {
        return saveSecret(context, PREFS_KEY_EXT_SOURCE, EXT_SOURCE_ALIAS, credential);
    }

    public static String loadExternalSourceCredential(Context context) {
        SecretLoadResult res = loadSecretWithStatus(context, PREFS_KEY_EXT_SOURCE, EXT_SOURCE_ALIAS);
        return "ok".equals(res.status) ? res.value : "";
    }

    public static boolean saveCloudDriveCredentials(Context context, String plainJson) {
        return saveSecret(context, PREFS_KEY_CLOUD_DRIVES, CLOUD_DRIVES_ALIAS, plainJson);
    }

    public static String loadCloudDriveCredentialsStatusJson(Context context) {
        return loadSecretStatusJson(context, PREFS_KEY_CLOUD_DRIVES, CLOUD_DRIVES_ALIAS);
    }

    public static boolean saveEmbyCredentials(Context context, String plainJson) {
        return saveSecret(context, PREFS_KEY_EMBY_SERVERS, EMBY_SERVERS_ALIAS, plainJson);
    }

    public static String loadEmbyCredentialsStatusJson(Context context) {
        return loadSecretStatusJson(context, PREFS_KEY_EMBY_SERVERS, EMBY_SERVERS_ALIAS);
    }

    private static boolean saveSecret(Context context, String entry, String alias, String plainJson) {
        if (context == null) {
            return false;
        }
        if (plainJson == null || plainJson.trim().isEmpty()) {
            return clearSecret(context, entry);
        }
        for (int attempt = 0; attempt < 2; attempt++) {
            try {
                SecretKey key = getOrCreateSecretKey(alias);
                Cipher cipher = Cipher.getInstance(TRANSFORMATION);
                cipher.init(Cipher.ENCRYPT_MODE, key);
                byte[] iv = cipher.getIV();
                if (iv == null || iv.length != GCM_IV_LENGTH) {
                    return false;
                }
                byte[] plainBytes = plainJson.getBytes(StandardCharsets.UTF_8);
                byte[] cipherBytes = cipher.doFinal(plainBytes);
                // Verify immediate AES-GCM decrypt round-trip (full content equality) before persisting.
                Cipher verifyCipher = Cipher.getInstance(TRANSFORMATION);
                verifyCipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(GCM_TAG_BITS, iv));
                byte[] verifiedPlain = verifyCipher.doFinal(cipherBytes);
                if (!Arrays.equals(verifiedPlain, plainBytes)) {
                    Log.w(TAG, "saveSecret_verify_mismatch entry=" + entry);
                    return false;
                }

                byte[] combined = new byte[GCM_IV_LENGTH + cipherBytes.length];
                System.arraycopy(iv, 0, combined, 0, GCM_IV_LENGTH);
                System.arraycopy(cipherBytes, 0, combined, GCM_IV_LENGTH, cipherBytes.length);

                String encoded = Base64.encodeToString(combined, Base64.NO_WRAP);
                SharedPreferences prefs = context.getApplicationContext()
                        .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
                if (!prefs.edit().putString(entry, encoded).commit()) {
                    Log.w(TAG, "saveSecret_commit_false entry=" + entry);
                    return false;
                }
                return encoded.equals(prefs.getString(entry, null));
            } catch (Exception ex) {
                Log.w(TAG, "saveSecret_failed entry=" + entry + " attempt=" + attempt + " err=" + ex.getClass().getSimpleName());
                // Only regenerate the alias on explicit permanent key invalidation; never destroy a valid existing key on transient keystore errors.
                if (attempt == 0 && isPermanentKeyInvalidation(ex)) {
                    deleteSecretKey(alias);
                    continue;
                }
                return false;
            }
        }
        return false;
    }

    private static boolean isPermanentKeyInvalidation(Throwable ex) {
        for (Throwable cur = ex; cur != null; cur = cur.getCause()) {
            if (cur instanceof KeyPermanentlyInvalidatedException) {
                return true;
            }
        }
        return false;
    }

    private static boolean isPermanentCipherCorruption(Throwable ex) {
        for (Throwable cur = ex; cur != null; cur = cur.getCause()) {
            if (cur instanceof AEADBadTagException
                    || cur instanceof BadPaddingException) {
                return true;
            }
        }
        return false;
    }

    private static final class SecretLoadResult {
        final String status; // ok | empty | transient_error | corrupt
        final String value;
        SecretLoadResult(String status, String value) {
            this.status = status;
            this.value = value;
        }
    }

    private static SecretLoadResult loadSecretWithStatus(Context context, String entry, String alias) {
        if (context == null) {
            return new SecretLoadResult("transient_error", "");
        }
        SharedPreferences prefs = context.getApplicationContext()
                .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        String encoded = prefs.getString(entry, null);
        if (encoded == null || encoded.isEmpty()) {
            return new SecretLoadResult("empty", "");
        }
        byte[] combined;
        try {
            combined = Base64.decode(encoded, Base64.NO_WRAP);
        } catch (IllegalArgumentException ex) {
            Log.w(TAG, "loadSecret_bad_base64 entry=" + entry + " err=" + ex.getClass().getSimpleName());
            clearSecret(context, entry);
            return new SecretLoadResult("corrupt", "");
        }
        if (combined.length <= GCM_IV_LENGTH + 16) {
            Log.w(TAG, "loadSecret_short_payload entry=" + entry + " len=" + combined.length);
            clearSecret(context, entry);
            return new SecretLoadResult("corrupt", "");
        }
        byte[] iv = new byte[GCM_IV_LENGTH];
        byte[] cipherBytes = new byte[combined.length - GCM_IV_LENGTH];
        System.arraycopy(combined, 0, iv, 0, GCM_IV_LENGTH);
        System.arraycopy(combined, GCM_IV_LENGTH, cipherBytes, 0, cipherBytes.length);

        for (int attempt = 0; attempt < 2; attempt++) {
            try {
                SecretKey key = loadExistingSecretKey(alias);
                if (key == null) {
                    // Android 14 keystore2 transient metadata failures can surface as missing alias;
                    // retry once and preserve ciphertext instead of wiping valid credentials.
                    Log.w(TAG, "loadSecret_key_unavailable entry=" + entry + " attempt=" + attempt);
                } else {
                    Cipher cipher = Cipher.getInstance(TRANSFORMATION);
                    cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(GCM_TAG_BITS, iv));
                    byte[] plainBytes = cipher.doFinal(cipherBytes);
                    return new SecretLoadResult("ok", new String(plainBytes, StandardCharsets.UTF_8));
                }
            } catch (Exception ex) {
                if (isPermanentKeyInvalidation(ex)) {
                    Log.w(TAG, "loadSecret_key_invalidated entry=" + entry + " err=" + ex.getClass().getSimpleName());
                    clearSecret(context, entry);
                    deleteSecretKey(alias);
                    return new SecretLoadResult("corrupt", "");
                }
                if (isPermanentCipherCorruption(ex)) {
                    Log.w(TAG, "loadSecret_corrupt entry=" + entry + " err=" + ex.getClass().getSimpleName());
                    clearSecret(context, entry);
                    return new SecretLoadResult("corrupt", "");
                }
                Log.w(TAG, "loadSecret_transient entry=" + entry + " attempt=" + attempt + " err=" + ex.getClass().getSimpleName());
            }
            if (attempt == 0) {
                try {
                    Thread.sleep(40L);
                } catch (InterruptedException ie) {
                    Thread.currentThread().interrupt();
                    return new SecretLoadResult("transient_error", "");
                }
            }
        }
        // Preserve stored ciphertext and key across transient keystore2 glitches (e.g. cold boot / wake).
        return new SecretLoadResult("transient_error", "");
    }

    private static boolean clearSecret(Context context, String entry) {
        if (context == null) {
            return false;
        }
        try {
            SharedPreferences prefs = context.getApplicationContext()
                    .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
            return prefs.edit().remove(entry).commit();
        } catch (Exception ignored) {
            return false;
        }
    }

    /**
     * Starts a non-blocking HTTP(S) GET request on a background thread so Unity's main
     * render loop never stalls, capturing every Set-Cookie header individually and
     * bypassing Unity's libcurl CurlCookieCache (which can prepend a guest sid Cookie header).
     */
    public static long startHttpGet(String urlStr, String cookieHeader, String userAgent, String referer) {
        return startHttpRequest("GET", urlStr, cookieHeader, userAgent, referer, "", "", false, READ_TIMEOUT_MS);
    }

    /**
     * Unified non-blocking HTTP(S) request (GET/POST/HEAD, text or binary) for all on-device
     * Bilibili API / subtitle / danmaku / short-link calls on Android.
     * Bypasses UnityWebRequest's libcurl CurlCookieCache and writes a single Cookie header
     * (assumes no global java.net.CookieHandler is installed; logs once if one is detected).
     */
    public static long startHttpRequest(
            String method,
            String urlStr,
            String cookieHeader,
            String userAgent,
            String referer,
            String origin,
            String formBody,
            boolean binaryResponse,
            int timeoutMs) {
        return startHttpRequestWithHeaders(
                method, urlStr, cookieHeader, userAgent, referer, origin, formBody, binaryResponse, timeoutMs, "");
    }

    /**
     * Extended non-blocking HTTP(S) request accepting optional extra headers serialized as a flat JSON object.
     * Restricted security headers (Cookie, Host, Content-Length, Content-Type) in extraHeadersJson are ignored.
     */
    public static long startHttpRequestWithHeaders(
            String method,
            String urlStr,
            String cookieHeader,
            String userAgent,
            String referer,
            String origin,
            String formBody,
            boolean binaryResponse,
            int timeoutMs,
            String extraHeadersJson) {
        pruneExpiredRequests();
        final long reqId = NEXT_REQ_ID.getAndIncrement();
        final RequestState state = new RequestState(System.currentTimeMillis());
        REQUESTS.put(reqId, state);
        try {
            state.future = HTTP_POOL.submit(() -> {
                if (state.cancelled.get()) {
                    REQUESTS.remove(reqId, state);
                    return;
                }
                String resultJson = executeHttpRequest(
                        state, method, urlStr, cookieHeader, userAgent, referer, origin, formBody, binaryResponse, timeoutMs, extraHeadersJson);
                synchronized (state) {
                    if (state.cancelled.get()) {
                        REQUESTS.remove(reqId, state);
                        return;
                    }
                    state.resultJson = resultJson;
                    state.done = true;
                }
            });
            return reqId;
        } catch (RejectedExecutionException ex) {
            REQUESTS.remove(reqId, state);
            Log.w(TAG, "http_queue_full");
            return 0L;
        }
    }

    /**
     * Polls and removes the completed result for a prior startHttpGet/startHttpRequest call.
     * Always returns "" (never null) while still in flight so Unity JNI CallStatic<string> is safe.
     */
    public static String pollHttpGetResult(long reqId) {
        RequestState state = REQUESTS.get(reqId);
        if (state == null) {
            return "";
        }
        synchronized (state) {
            if (!state.done || state.cancelled.get()) {
                return "";
            }
            REQUESTS.remove(reqId, state);
            String res = state.resultJson;
            state.resultJson = null;
            return res != null ? res : "";
        }
    }

    /** Atomically cancels queued or in-flight requests and discards any completed result. */
    public static void cancelHttpGet(long reqId) {
        if (reqId <= 0) return;
        RequestState state = REQUESTS.remove(reqId);
        if (state == null) return;
        HttpURLConnection connToClose;
        Future<?> futToCancel;
        synchronized (state) {
            state.cancelled.set(true);
            state.resultJson = null;
            connToClose = state.activeConn;
            state.activeConn = null;
            futToCancel = state.future;
        }
        if (futToCancel != null) {
            futToCancel.cancel(true);
        }
        if (connToClose != null) {
            try {
                connToClose.disconnect();
            } catch (Exception ignored) { }
        }
    }

    private static void pruneExpiredRequests() {
        long now = System.currentTimeMillis();
        for (Map.Entry<Long, RequestState> entry : REQUESTS.entrySet()) {
            RequestState st = entry.getValue();
            if (st == null || (now - st.createdAtMs) > RESULT_TTL_MS) {
                cancelHttpGet(entry.getKey());
            }
        }
    }

    private static String executeHttpRequest(
            RequestState state,
            String rawMethod,
            String urlStr,
            String cookieHeader,
            String userAgent,
            String referer,
            String origin,
            String formBody,
            boolean binaryResponse,
            int timeoutMs,
            String extraHeadersJson) {
        JSONObject out = new JSONObject();
        HttpURLConnection conn = null;
        try {
            if (state.cancelled.get()) {
                return "{\"ok\":false,\"statusCode\":0,\"error\":\"cancelled\",\"body\":\"\",\"setCookies\":[]}";
            }
            if (CookieHandler.getDefault() != null && WARNED_COOKIE_HANDLER.compareAndSet(false, true)) {
                Log.w(TAG, "unexpected_global_cookie_handler class=" + CookieHandler.getDefault().getClass().getSimpleName());
            }
            String method = rawMethod == null ? "GET" : rawMethod.trim().toUpperCase(Locale.ROOT);
            if (!"GET".equals(method) && !"POST".equals(method) && !"HEAD".equals(method)) {
                out.put("ok", false);
                out.put("statusCode", 0);
                out.put("error", "method_not_allowed");
                out.put("body", "");
                out.put("setCookies", new JSONArray());
                return out.toString();
            }
            if (!isAllowedEndpointUrl(urlStr)) {
                out.put("ok", false);
                out.put("statusCode", 0);
                out.put("error", "endpoint_not_allowed");
                out.put("body", "");
                out.put("setCookies", new JSONArray());
                return out.toString();
            }
            int clampedReadMs = Math.max(2000, Math.min(30000, timeoutMs > 0 ? timeoutMs : READ_TIMEOUT_MS));
            int clampedConnectMs = Math.min(clampedReadMs, CONNECT_TIMEOUT_MS);

            URL url = new URL(urlStr);
            conn = (HttpURLConnection) url.openConnection();
            synchronized (state) {
                if (state.cancelled.get()) {
                    conn.disconnect();
                    return "{\"ok\":false,\"statusCode\":0,\"error\":\"cancelled\",\"body\":\"\",\"setCookies\":[]}";
                }
                state.activeConn = conn;
            }
            conn.setRequestMethod(method);
            conn.setConnectTimeout(clampedConnectMs);
            conn.setReadTimeout(clampedReadMs);
            conn.setInstanceFollowRedirects(false);
            conn.setUseCaches(false);
            if (userAgent != null && !userAgent.isEmpty()) {
                conn.setRequestProperty("User-Agent", userAgent);
            }
            if (referer != null && !referer.isEmpty()) {
                conn.setRequestProperty("Referer", referer);
            }
            if (origin != null && !origin.isEmpty()) {
                conn.setRequestProperty("Origin", origin);
            }
            if (cookieHeader != null && !cookieHeader.isEmpty() && isAllowedCookieHost(urlStr)) {
                conn.setRequestProperty("Cookie", cookieHeader);
            }
            applyExtraHeaders(conn, extraHeadersJson);
            if ("POST".equals(method)) {
                if (state.cancelled.get()) {
                    return "{\"ok\":false,\"statusCode\":0,\"error\":\"cancelled\",\"body\":\"\",\"setCookies\":[]}";
                }
                byte[] postBytes = (formBody != null ? formBody : "").getBytes(StandardCharsets.UTF_8);
                conn.setDoOutput(true);
                conn.setRequestProperty("Content-Type", "application/x-www-form-urlencoded");
                conn.setFixedLengthStreamingMode(postBytes.length);
                try (OutputStream os = conn.getOutputStream()) {
                    os.write(postBytes);
                    os.flush();
                }
            }

            int status = conn.getResponseCode();
            boolean truncated = false;
            byte[] rawBytes = null;
            if (!"HEAD".equals(method)) {
                InputStream stream = (status >= 200 && status < 400) ? conn.getInputStream() : conn.getErrorStream();
                int limit = binaryResponse ? MAX_BINARY_BODY_BYTES : MAX_BODY_BYTES;
                BoundedBytes bounded = readStreamBytesBounded(stream, limit);
                rawBytes = bounded.bytes;
                truncated = bounded.truncated;
            }

            JSONArray setCookies = new JSONArray();
            Map<String, List<String>> headers = conn.getHeaderFields();
            if (headers != null) {
                for (Map.Entry<String, List<String>> entry : headers.entrySet()) {
                    if (entry.getKey() != null && entry.getKey().equalsIgnoreCase("Set-Cookie") && entry.getValue() != null) {
                        for (String rawCookie : entry.getValue()) {
                            if (rawCookie != null && !rawCookie.isEmpty()) {
                                setCookies.put(rawCookie);
                            }
                        }
                    }
                }
            }

            boolean ok = status >= 200 && status < 300 && !truncated;
            out.put("ok", ok);
            out.put("statusCode", status);
            if (truncated) {
                out.put("error", "body_too_large");
                out.put("body", "");
                if (binaryResponse) {
                    out.put("bodyBase64", "");
                }
            } else if (binaryResponse) {
                out.put("body", "");
                out.put("bodyBase64", rawBytes != null && rawBytes.length > 0
                        ? Base64.encodeToString(rawBytes, Base64.NO_WRAP) : "");
            } else {
                out.put("body", rawBytes != null && rawBytes.length > 0
                        ? new String(rawBytes, StandardCharsets.UTF_8) : "");
            }
            out.put("setCookies", setCookies);
            String location = conn.getHeaderField("Location");
            if (location != null) {
                out.put("location", location);
            }
            return out.toString();
        } catch (Exception ex) {
            try {
                out.put("ok", false);
                out.put("statusCode", 0);
                out.put("error", state.cancelled.get() ? "cancelled" : ex.getClass().getSimpleName());
                out.put("body", "");
                out.put("setCookies", new JSONArray());
                return out.toString();
            } catch (Exception ignored) {
                return "{\"ok\":false,\"statusCode\":0,\"error\":\"io\",\"body\":\"\",\"setCookies\":[]}";
            }
        } finally {
            synchronized (state) {
                if (state.activeConn == conn) {
                    state.activeConn = null;
                }
            }
            if (conn != null) {
                try {
                    conn.disconnect();
                } catch (Exception ignored) { }
            }
        }
    }

    private static void applyExtraHeaders(HttpURLConnection conn, String extraHeadersJson) {
        if (conn == null || extraHeadersJson == null || extraHeadersJson.isEmpty()) {
            return;
        }
        JSONObject obj;
        try {
            obj = new JSONObject(extraHeadersJson);
        } catch (Exception ignored) {
            return;
        }
        java.util.Iterator<String> keys = obj.keys();
        while (keys.hasNext()) {
            String rawKey = keys.next();
            if (rawKey == null || obj.isNull(rawKey)) continue;
            String key = rawKey.trim();
            if (!isValidHeaderName(key) || isRestrictedExtraHeader(key)) continue;
            Object rawVal = obj.opt(rawKey);
            if (!(rawVal instanceof String)) continue;
            String val = (String) rawVal;
            if (val.isEmpty() || hasControlChars(val)) continue;
            try {
                conn.setRequestProperty(key, val);
            } catch (Exception ignored) { }
        }
    }

    private static boolean isRestrictedExtraHeader(String key) {
        return key.equalsIgnoreCase("Cookie")
                || key.equalsIgnoreCase("Host")
                || key.equalsIgnoreCase("Content-Length")
                || key.equalsIgnoreCase("Content-Type")
                || key.equalsIgnoreCase("Transfer-Encoding")
                || key.equalsIgnoreCase("Authorization")
                || key.equalsIgnoreCase("Proxy-Authorization")
                || key.equalsIgnoreCase("User-Agent")
                || key.equalsIgnoreCase("Referer")
                || key.equalsIgnoreCase("Origin")
                || key.equalsIgnoreCase("Connection")
                || key.equalsIgnoreCase("Upgrade")
                || key.equalsIgnoreCase("Expect");
    }

    private static boolean isValidHeaderName(String name) {
        if (name == null || name.isEmpty() || name.length() > 128) return false;
        for (int i = 0; i < name.length(); i++) {
            char c = name.charAt(i);
            boolean ok = (c >= 'A' && c <= 'Z')
                    || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9')
                    || c == '-' || c == '_' || c == '.';
            if (!ok) return false;
        }
        return true;
    }

    private static boolean hasControlChars(String s) {
        if (s == null) return false;
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if ((c < 0x20 && c != '\t') || c == 0x7F) return true;
        }
        return false;
    }

    private static boolean isAllowedEndpointUrl(String urlStr) {
        if (urlStr == null || urlStr.trim().isEmpty()) {
            return false;
        }
        try {
            URI uri = URI.create(urlStr.trim());
            String scheme = uri.getScheme() == null ? "" : uri.getScheme().toLowerCase(Locale.ROOT);
            String host = uri.getHost() == null ? "" : uri.getHost().toLowerCase(Locale.ROOT);
            if (host.isEmpty()) {
                return false;
            }
            if ("127.0.0.1".equals(host) || "localhost".equals(host) || "::1".equals(host)) {
                return "http".equals(scheme) || "https".equals(scheme);
            }
            if (!"https".equals(scheme)) {
                return false;
            }
            return "bilibili.com".equals(host)
                    || host.endsWith(".bilibili.com")
                    || "hdslb.com".equals(host)
                    || host.endsWith(".hdslb.com")
                    || "b23.tv".equals(host)
                    || host.endsWith(".b23.tv")
                    || "bili2233.cn".equals(host)
                    || host.endsWith(".bili2233.cn");
        } catch (Exception ignored) {
            return false;
        }
    }

    private static boolean isAllowedCookieHost(String urlStr) {
        if (urlStr == null || urlStr.trim().isEmpty()) {
            return false;
        }
        try {
            URI uri = URI.create(urlStr.trim());
            String scheme = uri.getScheme() == null ? "" : uri.getScheme().toLowerCase(Locale.ROOT);
            String host = uri.getHost() == null ? "" : uri.getHost().toLowerCase(Locale.ROOT);
            if ("127.0.0.1".equals(host) || "localhost".equals(host) || "::1".equals(host)) {
                return "http".equals(scheme) || "https".equals(scheme);
            }
            return "https".equals(scheme) && ("bilibili.com".equals(host) || host.endsWith(".bilibili.com"));
        } catch (Exception ignored) {
            return false;
        }
    }

    private static final class BoundedBytes {
        final byte[] bytes;
        final boolean truncated;
        BoundedBytes(byte[] bytes, boolean truncated) {
            this.bytes = bytes;
            this.truncated = truncated;
        }
    }

    private static BoundedBytes readStreamBytesBounded(InputStream in, int maxBytes) throws IOException {
        if (in == null) {
            return new BoundedBytes(new byte[0], false);
        }
        try (InputStream stream = in; ByteArrayOutputStream out = new ByteArrayOutputStream()) {
            byte[] buf = new byte[4096];
            int total = 0;
            boolean truncated = false;
            int read;
            while ((read = stream.read(buf)) != -1) {
                int remaining = maxBytes - total;
                if (remaining <= 0) {
                    truncated = true;
                    break;
                }
                int count = Math.min(read, remaining);
                out.write(buf, 0, count);
                total += count;
                if (count < read) {
                    truncated = true;
                    break;
                }
            }
            return new BoundedBytes(out.toByteArray(), truncated);
        }
    }

    private static void deleteSecretKey(String alias) {
        synchronized (KEY_LOCK) {
            try {
                KeyStore ks = KeyStore.getInstance(KEYSTORE_PROVIDER);
                ks.load(null);
                if (ks.containsAlias(alias)) {
                    ks.deleteEntry(alias);
                }
            } catch (Exception ignored) { }
        }
    }

    private static SecretKey loadExistingSecretKey(String alias) throws Exception {
        synchronized (KEY_LOCK) {
            KeyStore ks = KeyStore.getInstance(KEYSTORE_PROVIDER);
            ks.load(null);
            Key key = ks.getKey(alias, null);
            return (key instanceof SecretKey) ? (SecretKey) key : null;
        }
    }

    private static SecretKey getOrCreateSecretKey(String alias) throws Exception {
        synchronized (KEY_LOCK) {
            SecretKey existing = loadExistingSecretKey(alias);
            if (existing != null) {
                return existing;
            }
            KeyGenerator keyGen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE_PROVIDER);
            KeyGenParameterSpec spec = new KeyGenParameterSpec.Builder(
                    alias,
                    KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .setKeySize(256)
                    .build();
            keyGen.init(spec);
            return keyGen.generateKey();
        }
    }
}
