package com.abplayer.xr;

import android.content.Context;
import android.hardware.HardwareBuffer;
import android.media.Image;
import android.media.ImageReader;
import android.net.Uri;
import android.os.*;
import android.util.Log;
import android.view.Surface;
import androidx.media3.common.*;
import androidx.media3.common.text.Cue;
import androidx.media3.common.text.CueGroup;
import androidx.media3.database.StandaloneDatabaseProvider;
import androidx.media3.datasource.*;
import androidx.media3.datasource.cache.*;
import androidx.media3.datasource.okhttp.OkHttpDataSource;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.SeekParameters;
import androidx.media3.exoplayer.trackselection.DefaultTrackSelector;
import androidx.media3.exoplayer.source.ConcatenatingMediaSource2;
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory;
import androidx.media3.exoplayer.source.FilteringMediaSource;
import androidx.media3.exoplayer.source.MediaSource;
import androidx.media3.exoplayer.source.MergingMediaSource;
import androidx.media3.exoplayer.source.SingleSampleMediaSource;
import androidx.media3.exoplayer.upstream.DefaultLoadErrorHandlingPolicy;
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy;
import com.unity3d.player.UnityPlayer;
import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.*;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import okhttp3.*;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * Unity JNI entry points, Media3 1.4.1 dual-track / durl / sidecar-subtitle playback,
 * per-track per-hop header scoping, cache isolation, and primary/spare decoder lifecycle.
 */
public final class PlayerAPI implements VideoOutput.Events {
    static { System.loadLibrary("vulkansurface"); }
    private native boolean SendHardwareBufferToNative(HardwareBuffer buffer, int resourceId, boolean scene);
    static native long BindHardwareBufferToOesTexture(HardwareBuffer buffer, int oesTexId);
    static native void DestroyHardwareBufferEglImage(long eglImageHandle);
    private static native boolean CreateNoConfigEglContext(long displayHandle, long pbufferHandle, int clientVersion);
    private static native void DestroyCurrentEglContext(long displayHandle);
    static boolean createNoConfigEglContext(long displayHandle, long pbufferHandle, int clientVersion) {
        try {
            return CreateNoConfigEglContext(displayHandle, pbufferHandle, clientVersion);
        } catch (UnsatisfiedLinkError | RuntimeException e) {
            Log.w("PicoHdr", "Native no-config EGL context bridge unavailable", e);
            return false;
        }
    }
    static void destroyCurrentEglContext(long displayHandle) {
        try {
            DestroyCurrentEglContext(displayHandle);
        } catch (UnsatisfiedLinkError | RuntimeException ignored) {}
    }
    private volatile boolean disposed;

    private static final class Lease {
        final PlayerAPI owner;
        final ImageReader reader; final Image image; final HardwareBuffer buffer;
        String tag;
        VideoOutput.Input flat;
        final long swapNs;
        final HardwareFrames.SceneStats scene;
        final int formatCode;
        boolean importFailed;
        Runnable onImportFailed;
        Lease(PlayerAPI owner, ImageReader reader, Image image, HardwareBuffer buffer, String tag,
              VideoOutput.Input flat, long swapNs, HardwareFrames.SceneStats scene, int formatCode) {
            this.owner = owner;
            this.reader = reader; this.image = image; this.buffer = buffer;
            this.tag = tag; this.flat = flat; this.swapNs = swapNs; this.scene = scene;
            this.formatCode = formatCode;
        }
        void forgetTag() { tag = null; flat = null; }
    }
    private static final Map<Integer, Lease> leases = new HashMap<>();
    private static final Set<ImageReader> retiredReaders = new HashSet<>();
    private static int nextResource;
    // An unread tag is waiting for Unity. A consumed lease still owns an Image
    // until Vulkan releases it at a safe GPU frame. Bound both independently.
    static final int READY = 0, WAIT_UNITY = 1, WAIT_RELEASE = 2;
    static synchronized int frameCapacity(ImageReader reader, int maxImages,
                                          HardwareFrames.SceneStats scene, int preparing) {
        int unread = preparing, held = preparing;
        for (Lease lease : leases.values()) {
            if (lease.reader == reader) held++;
            if (lease.tag == null) continue;
            if (scene == null || lease.scene != scene || lease.reader != reader) return WAIT_UNITY;
            unread++;
        }
        if (unread >= (scene == null ? 1 : 2)) return WAIT_UNITY;
        // A scene reserves the image on the fence thread in 'preparing'.
        int limit = scene == null ? Math.max(2, maxImages - 1) : maxImages;
        return held >= limit ? WAIT_RELEASE : READY;
    }
    static synchronized void clearSubmitted() {
        for (Lease lease : leases.values()) lease.forgetTag();
    }
    public static synchronized String ConsumeTextureTag(int id) {
        Lease lease = leases.get(id);
        if (lease == null || lease.tag == null) return "";
        String tag = lease.tag;
        // PICO flat only. Keep both ends on the same monotonic clock. A
        // swap measures submission to EGL, not when a photon reached the eye.
        if (lease.flat != null)
            tag += ",0," + lease.flat.picoFlatSeq + "," + ((System.nanoTime() - lease.swapNs) / 1000L);
        if (lease.scene != null) lease.scene.consumed.incrementAndGet();
        lease.forgetTag();
        return tag;
    }
    boolean submitBuffer(String tag, ImageReader reader, Image image, HardwareBuffer buffer, int maxImages,
                         VideoOutput.Input flat, long swapNs, HardwareFrames.SceneStats scene) {
        return submitBuffer(tag, reader, image, buffer, maxImages, flat, swapNs, scene, 0);
    }
    boolean submitBuffer(String tag, ImageReader reader, Image image, HardwareBuffer buffer, int maxImages,
                         VideoOutput.Input flat, long swapNs, HardwareFrames.SceneStats scene, int formatCode) {
        int id;
        synchronized (PlayerAPI.class) {
            if (disposed || frameCapacity(reader, maxImages, scene, 0) != READY) {
                image.close(); buffer.close(); return false;
            }
            do { id = ++nextResource; } while (id == 0 || leases.containsKey(id));
            leases.put(id, new Lease(this, reader, image, buffer, tag, flat, swapNs, scene, formatCode));
        }
        try {
            if (!SendHardwareBufferToNative(buffer, id, scene != null)) {
                releaseSpecificResource(id);
                return false;
            }
            return true;
        }
        catch (RuntimeException | LinkageError e) {
            releaseSpecificResource(id); throw e;
        }
    }
    static synchronized void retireReader(ImageReader reader) {
        for (Lease lease : leases.values()) if (lease.reader == reader) { retiredReaders.add(reader); return; }
        retiredReaders.remove(reader); reader.close();
    }
    public static void releaseSpecificResource(int id) {
        Runnable onFailed = null;
        synchronized (PlayerAPI.class) {
            Lease lease = leases.remove(id);
            if (lease == null) return;
            if (lease.importFailed) onFailed = lease.onImportFailed;
            lease.image.close(); lease.buffer.close();
            if (retiredReaders.contains(lease.reader)) retireReader(lease.reader);
        }
        if (onFailed != null) onFailed.run();
    }

    private static final long VIDEO_CACHE_MAX_BYTES = 1073741824L;
    private static final int MAX_FAILOVER_ATTEMPTS = 6;
    private static final OkHttpClient SHARED_HTTP = new OkHttpClient.Builder()
        .connectTimeout(8, TimeUnit.SECONDS)
        .readTimeout(12, TimeUnit.SECONDS)
        .writeTimeout(15, TimeUnit.SECONDS)
        .build();
    private static final LoadErrorHandlingPolicy FAST_FAILOVER_POLICY = new DefaultLoadErrorHandlingPolicy() {
        @Override
        public long getRetryDelayMsFor(LoadErrorInfo loadErrorInfo) {
            if (loadErrorInfo != null) {
                for (Throwable t = loadErrorInfo.exception; t != null; t = t.getCause()) {
                    if (t instanceof HttpDataSource.InvalidResponseCodeException) {
                        int code = ((HttpDataSource.InvalidResponseCodeException) t).responseCode;
                        if (code == 403 || code == 404 || code == 410) {
                            return C.TIME_UNSET;
                        }
                    }
                }
                if (loadErrorInfo.errorCount > 1) {
                    return C.TIME_UNSET;
                }
            }
            long baseDelay = super.getRetryDelayMsFor(loadErrorInfo);
            return baseDelay == C.TIME_UNSET ? C.TIME_UNSET : 300L;
        }

        @Override
        public int getMinimumLoadableRetryCount(int dataType) {
            return 2;
        }
    };
    private static final Object CACHE_LOCK = new Object();
    private static volatile SimpleCache videoCache;
    private static volatile boolean videoCacheUnavailable;
    private static volatile boolean cacheWarmStarted;

    private static void warmVideoCacheAsync(Context context) {
        if (cacheWarmStarted || videoCache != null || videoCacheUnavailable || context == null) return;
        cacheWarmStarted = true;
        Context app = context.getApplicationContext();
        Thread t = new Thread(() -> ensureVideoCache(app), "ABPlayerCacheWarm");
        t.setDaemon(true);
        t.start();
    }
    private static SimpleCache ensureVideoCache(Context context) {
        if (videoCache != null || videoCacheUnavailable || context == null) return videoCache;
        synchronized (CACHE_LOCK) {
            if (videoCache == null && !videoCacheUnavailable) {
                try {
                    File dir = new File(context.getCacheDir(), "hls_video_cache");
                    videoCache = new SimpleCache(dir, new LeastRecentlyUsedCacheEvictor(VIDEO_CACHE_MAX_BYTES), new StandaloneDatabaseProvider(context));
                    Log.i("PlayerAPI", "video_cache_ready path=" + dir.getAbsolutePath() + " bytes=" + videoCache.getCacheSpace());
                } catch (Exception e) {
                    videoCacheUnavailable = true;
                    Log.w("PlayerAPI", "Video cache unavailable, using direct network", e);
                }
            }
            return videoCache;
        }
    }
    private static SimpleCache getVideoCacheIfReady(Context context) {
        SimpleCache ready = videoCache;
        if (ready != null) return ready;
        if (!videoCacheUnavailable) warmVideoCacheAsync(context);
        return null;
    }

    private static String shortHash(String input) {
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256").digest((input == null ? "" : input).getBytes(StandardCharsets.UTF_8));
            StringBuilder hex = new StringBuilder(16);
            for (int i = 0; i < 8; i++) hex.append(String.format(Locale.ROOT, "%02x", digest[i] & 255));
            return hex.toString();
        } catch (Exception e) {
            return Integer.toHexString((input == null ? "" : input).hashCode());
        }
    }

    private static String authCacheScope(String origin, Map<String, String> headers) {
        if (headers == null || headers.isEmpty()) return "";
        List<String> names = new ArrayList<>(headers.keySet());
        Collections.sort(names);
        StringBuilder sb = new StringBuilder();
        if (origin != null) sb.append(origin);
        for (String name : names) sb.append('\n').append(name).append('=').append(headers.get(name));
        return shortHash(sb.toString());
    }

    private static boolean isLoopbackHost(String rawUrl) {
        if (rawUrl == null || rawUrl.isEmpty()) return false;
        HttpUrl url = HttpUrl.parse(rawUrl);
        return isLoopbackHost(url);
    }

    private static boolean isLoopbackHost(HttpUrl url) {
        if (url == null) return false;
        String host = url.host();
        return "127.0.0.1".equals(host) || "localhost".equalsIgnoreCase(host) || "::1".equals(host);
    }

    private static final long HIGH_BITRATE_BPS = 25_000_000L;
    private static final long LOCAL_HIGH_BITRATE_BPS = 18_000_000L;
    private static final long MEDIUM_BITRATE_BPS = 10_000_000L;
    private static final int HIGH_BITRATE_TARGET_BYTES = 96 * 1024 * 1024;
    private static final int LOCAL_TARGET_BYTES = 64 * 1024 * 1024;

    private static boolean isLocalNetworkUrl(String rawUrl) {
        if (rawUrl == null || rawUrl.trim().isEmpty()) return false;
        String trimmed = rawUrl.trim();
        if (trimmed.regionMatches(true, 0, "file://", 0, 7)) return true;
        if (SmbDataSource.isSmbUri(trimmed)) return true;
        HttpUrl url = HttpUrl.parse(trimmed);
        if (url == null) return false;
        String host = url.host().toLowerCase(Locale.ROOT);
        if ("localhost".equals(host) || "::1".equals(host) || host.endsWith(".local")
                || host.startsWith("127.") || host.startsWith("10.") || host.startsWith("192.168.")) {
            return true;
        }
        if (host.startsWith("172.")) {
            String[] parts = host.split("\\.");
            if (parts.length == 4) {
                try {
                    int second = Integer.parseInt(parts[1]);
                    return second >= 16 && second <= 31;
                } catch (NumberFormatException ignored) {
                    return false;
                }
            }
        }
        return false;
    }

    private static DefaultLoadControl buildLoadControl(Descriptor d, boolean standby) {
        long bw = (d != null && d.videoTrack != null) ? Math.max(0L, d.videoTrack.bandwidth) : 0L;
        boolean isLocal = d != null && ("local".equalsIgnoreCase(d.source) || isLocalNetworkUrl(d.primaryUrl()));
        boolean high = bw >= HIGH_BITRATE_BPS || (isLocal && bw >= LOCAL_HIGH_BITRATE_BPS);
        if (d != null && d.primaryUrl() != null && d.primaryUrl().contains("/api/spatial/enhance/")) {
            // Ultra-low-latency LAN profile for PC realtime enhancement streams (0.5s short-GOP memory HLS).
            int playMs = standby ? 350 : 250;
            int rebufferMs = 600;
            int minMs = 1500;
            int maxMs = 4500;
            Log.i("PlayerAPI", "buffer_profile enhance_realtime minMs=" + minMs + " maxMs=" + maxMs
                + " playMs=" + playMs + " rebufferMs=" + rebufferMs + " standby=" + standby);
            return new DefaultLoadControl.Builder()
                .setBufferDurationsMs(minMs, maxMs, playMs, rebufferMs)
                .setPrioritizeTimeOverSizeThresholds(true)
                .build();
        }
        if (d != null && (VodLoadControl.applies(d.primaryUrl(), d.live, d.seekable)
                || SmbDataSource.appliesVodLoadControl(d.primaryUrl(), d.live, d.seekable))) {
            long audio = d.hasAudioTrack() ? Math.max(0L, d.audioTrack.bandwidth) : 0;
            long total = bw <= 0 ? 0 : Math.min(bw, Integer.MAX_VALUE) + Math.min(audio, Integer.MAX_VALUE);
            Log.i("PlayerAPI", "buffer_profile bw=" + total + " local=" + isLocal
                + " minMs=" + VodLoadControl.MIN_MS + " maxMs=" + VodLoadControl.MAX_MS
                + " heapMiB=" + Runtime.getRuntime().maxMemory() / (1024 * 1024)
                + " adaptive=true vod=true standby=" + standby);
            return new VodLoadControl(high, total, standby);
        }
        // Keep the original live, local-file and growing HLS profiles.
        int minMs;
        int maxMs;
        int playMs;
        int rebufferMs;
        int targetBytes;
        boolean prioritizeTime;
        if (high) {
            minMs = 8000;
            maxMs = 25000;
            playMs = 1200;
            rebufferMs = 3000;
            targetBytes = HIGH_BITRATE_TARGET_BYTES;
            prioritizeTime = false;
        } else if (isLocal || bw >= MEDIUM_BITRATE_BPS) {
            minMs = 5000;
            maxMs = 18000;
            playMs = 1000;
            rebufferMs = 2500;
            targetBytes = LOCAL_TARGET_BYTES;
            prioritizeTime = false;
        } else {
            minMs = 2500;
            maxMs = 10000;
            playMs = 800;
            rebufferMs = 2000;
            targetBytes = C.LENGTH_UNSET;
            prioritizeTime = true;
        }
        Log.i("PlayerAPI", "buffer_profile bw=" + bw + " local=" + isLocal
            + " minMs=" + minMs + " maxMs=" + maxMs + " targetMB=" + (targetBytes > 0 ? targetBytes / (1024 * 1024) : -1));
        DefaultLoadControl.Builder builder = new DefaultLoadControl.Builder()
            .setBufferDurationsMs(minMs, maxMs, playMs, rebufferMs)
            .setPrioritizeTimeOverSizeThresholds(prioritizeTime);
        if (targetBytes > 0) {
            builder.setTargetBufferBytes(targetBytes);
        }
        return builder.build();
    }

    private static boolean isHttpUri(Uri uri) {
        if (uri == null) return false;
        String scheme = uri.getScheme();
        return "http".equalsIgnoreCase(scheme) || "https".equalsIgnoreCase(scheme);
    }

    private static final class TrackSpec {
        final List<String> urls = new ArrayList<>();
        final Map<String, String> headers = new LinkedHashMap<>();
        String mimeType = "";
        String cacheKey = "";
        boolean bypassCache = true;
        boolean strictOriginHeaders = false;
        String headerScopeOrigin = "";
        long durationMs = 0L;
        long bandwidth = 0L;

        String urlAt(int idx) {
            if (urls.isEmpty()) return "";
            int clamped = Math.max(0, Math.min(idx, urls.size() - 1));
            return urls.get(clamped);
        }
    }

    private static final class SubtitleSpec {
        String uri = "";
        String label = "";
        String language = "";
        String mimeType = "";
        final Map<String, String> headers = new LinkedHashMap<>();
    }

    private static final class Descriptor {
        String contentKey = "";
        String source = "";
        long aid;
        long cid;
        int partPage = 1;
        int avmFileId;
        String mimeType = "";
        boolean seekable = true;
        boolean live;
        boolean bypassCache = true;
        boolean isExternalLaunch;
        boolean bilibiliRangeCompat;
        boolean picoHdrOriginal;
        int deliveryId;
        int authVersion;
        String activeQuality = "";
        TrackSpec videoTrack;
        TrackSpec audioTrack;
        TrackSpec fallbackAudioTrack;
        final List<TrackSpec> durlSegments = new ArrayList<>();
        final List<SubtitleSpec> subtitles = new ArrayList<>();

        String primaryUrl() {
            if (videoTrack != null && !videoTrack.urls.isEmpty()) return videoTrack.urls.get(0);
            if (!durlSegments.isEmpty() && !durlSegments.get(0).urls.isEmpty()) return durlSegments.get(0).urls.get(0);
            return "";
        }

        boolean hasAudioTrack() {
            return audioTrack != null && !audioTrack.urls.isEmpty();
        }

        TrackSpec activeAudioTrack(Slot s) {
            if (s != null && s.usingFallbackAudio && fallbackAudioTrack != null && !fallbackAudioTrack.urls.isEmpty()) {
                return fallbackAudioTrack;
            }
            return audioTrack;
        }

        boolean isDurl() {
            return (videoTrack == null || videoTrack.urls.isEmpty()) && !durlSegments.isEmpty();
        }

        String signature() {
            StringBuilder sb = new StringBuilder(256);
            sb.append(contentKey).append('|').append(source).append('|')
              .append(cid).append('|').append(avmFileId).append('|')
              .append(activeQuality).append('|').append(authVersion).append('|')
              .append(deliveryId).append('|').append(primaryUrl()).append('|');
            if (videoTrack != null) sb.append(authCacheScope(videoTrack.headerScopeOrigin, videoTrack.headers));
            sb.append('|');
            if (audioTrack != null && !audioTrack.urls.isEmpty()) {
                sb.append(audioTrack.urls.get(0)).append(':').append(authCacheScope(audioTrack.headerScopeOrigin, audioTrack.headers));
            }
            sb.append('|');
            for (TrackSpec seg : durlSegments) {
                if (!seg.urls.isEmpty()) sb.append(seg.urls.get(0)).append(';');
            }
            sb.append('|');
            for (SubtitleSpec sub : subtitles) {
                sb.append(sub.uri).append(';');
            }
            if (bilibiliRangeCompat) sb.append("|bili-bounded-range");
            return shortHash(sb.toString());
        }

        static Descriptor fromLegacy(String url, String content, String headersJson) {
            Descriptor d = new Descriptor();
            d.contentKey = content == null ? "" : content;
            d.seekable = true;
            d.bypassCache = false;
            TrackSpec v = new TrackSpec();
            if (url != null && !url.trim().isEmpty()) v.urls.add(url.trim());
            v.bypassCache = false;
            v.strictOriginHeaders = true;
            v.headers.putAll(parseHeadersJsonObject(headersJson));
            d.videoTrack = v;
            return d;
        }

        static Descriptor fromJson(String descriptorJson) throws Exception {
            JSONObject root = new JSONObject(descriptorJson == null || descriptorJson.trim().isEmpty() ? "{}" : descriptorJson);
            Descriptor d = new Descriptor();
            d.contentKey = root.optString("contentKey", "");
            d.source = root.optString("source", "");
            d.aid = root.optLong("aid", 0L);
            d.cid = root.optLong("cid", 0L);
            d.partPage = root.optInt("partPage", 1);
            d.avmFileId = root.optInt("avmFileId", 0);
            d.mimeType = root.optString("mimeType", "");
            d.seekable = root.optBoolean("seekable", true);
            d.live = root.optBoolean("live", false);
            d.bypassCache = root.optBoolean("bypassCache", true);
            d.isExternalLaunch = root.optBoolean("isExternalLaunch", false);
            d.picoHdrOriginal = !d.isExternalLaunch && d.avmFileId > 0 && "local".equals(d.source)
                && root.optBoolean("picoHdrOriginal", false);
            d.deliveryId = root.optInt("deliveryId", 0);
            d.authVersion = root.optInt("authVersion", 0);
            d.activeQuality = root.optString("activeQuality", "");

            JSONObject videoObj = root.optJSONObject("videoTrack");
            if (videoObj != null) {
                TrackSpec v = parseTrack(videoObj, d.bypassCache, d.mimeType);
                if (!v.urls.isEmpty()) d.videoTrack = v;
            }
            JSONObject audioObj = root.optJSONObject("audioTrack");
            if (audioObj != null) {
                TrackSpec a = parseTrack(audioObj, d.bypassCache, "");
                if (!a.urls.isEmpty()) d.audioTrack = a;
            }
            JSONObject fallbackAudioObj = root.optJSONObject("fallbackAudioTrack");
            if (fallbackAudioObj != null) {
                TrackSpec fa = parseTrack(fallbackAudioObj, d.bypassCache, "");
                if (!fa.urls.isEmpty()) d.fallbackAudioTrack = fa;
            }
            JSONArray durlArr = root.optJSONArray("durlSegments");
            if (durlArr != null) {
                for (int i = 0; i < durlArr.length(); i++) {
                    JSONObject segObj = durlArr.optJSONObject(i);
                    if (segObj == null) continue;
                    TrackSpec seg = parseTrack(segObj, d.bypassCache, d.mimeType);
                    if (!seg.urls.isEmpty()) d.durlSegments.add(seg);
                }
            }
            d.bilibiliRangeCompat = root.optBoolean("bilibiliRangeCompat", false)
                && !d.isExternalLaunch && "bilibili".equals(d.source) && d.contentKey.startsWith("bili:")
                && d.videoTrack != null && d.durlSegments.isEmpty();
            JSONArray subArr = root.optJSONArray("subtitles");
            if (subArr != null) {
                for (int i = 0; i < subArr.length(); i++) {
                    JSONObject subObj = subArr.optJSONObject(i);
                    if (subObj == null) continue;
                    String uri = subObj.optString("uri", "").trim();
                    if (uri.isEmpty()) continue;
                    SubtitleSpec sub = new SubtitleSpec();
                    sub.uri = uri;
                    sub.label = subObj.optString("label", "");
                    sub.language = subObj.optString("language", "");
                    sub.mimeType = subObj.optString("mimeType", "");
                    JSONObject subHeaders = subObj.optJSONObject("headers");
                    if (subHeaders != null) sub.headers.putAll(parseHeadersFromJsonObject(subHeaders));
                    d.subtitles.add(sub);
                }
            }
            return d;
        }

        private static TrackSpec parseTrack(JSONObject obj, boolean defaultBypassCache, String fallbackMime) {
            TrackSpec t = new TrackSpec();
            JSONArray urlsArr = obj.optJSONArray("urls");
            if (urlsArr != null) {
                for (int i = 0; i < urlsArr.length(); i++) {
                    String u = urlsArr.optString(i, "").trim();
                    if (!u.isEmpty()) t.urls.add(u);
                }
            }
            JSONObject headersObj = obj.optJSONObject("headers");
            if (headersObj != null) {
                t.headers.putAll(parseHeadersFromJsonObject(headersObj));
            }
            t.mimeType = obj.optString("mimeType", fallbackMime == null ? "" : fallbackMime);
            t.cacheKey = obj.optString("cacheKey", "");
            t.bypassCache = obj.optBoolean("bypassCache", defaultBypassCache);
            t.strictOriginHeaders = obj.optBoolean("strictOriginHeaders", false);
            t.headerScopeOrigin = obj.optString("headerScopeOrigin", "");
            t.durationMs = obj.optLong("durationMs", 0L);
            t.bandwidth = obj.optLong("bandwidth", 0L);
            return t;
        }
    }

    private static Map<String, String> parseHeadersJsonObject(String jsonStr) {
        if (jsonStr == null || jsonStr.trim().isEmpty()) return Collections.emptyMap();
        try {
            return parseHeadersFromJsonObject(new JSONObject(jsonStr));
        } catch (Exception e) {
            return Collections.emptyMap();
        }
    }

    private static Map<String, String> parseHeadersFromJsonObject(JSONObject json) {
        Map<String, String> raw = new LinkedHashMap<>();
        if (json == null) return raw;
        for (Iterator<String> it = json.keys(); it.hasNext(); ) {
            String name = it.next();
            if (name == null) continue;
            Object val = json.opt(name);
            if (val != null && val != JSONObject.NULL) {
                raw.put(name, String.valueOf(val));
            }
        }
        return ExternalLaunchParser.sanitizeHeaders(raw);
    }

    final Handler main = new Handler(Looper.getMainLooper());
    private final Context context = UnityPlayer.currentActivity.getApplicationContext();
    final VideoOutput output = new VideoOutput(context, this, this);
    private String receiver = "MyVulkanSurfacePlugin";
    volatile Slot active;
    Slot spare, fading;
    public int pollFilmDynamics() {
        Slot slot = active;
        return slot == null ? 0 : slot.dynamics.poll(System.nanoTime());
    }
    public long pollSceneDynamics() {
        Slot slot = active;
        return slot == null ? 0L : slot.dynamics.pollScene(System.nanoTime());
    }
    private float playbackVolume = 1f;
    private float playbackSpeed = 1f;
    private volatile boolean wantPlay;
    private boolean flat = true, pano, sendTime = true, sendProgress = true;
    private final BilibiliMirror.History videoCdn = new BilibiliMirror.History(), audioCdn = new BilibiliMirror.History();
    private int routeVersion;

    static final class Slot {
        final VideoOutput.Input input;
        final FilmDynamics dynamics = new FilmDynamics();
        final VodLoadControl.MediaTransferMeter transferMeter = new VodLoadControl.MediaTransferMeter();
        final VodLoadControl.LoadingState loading = new VodLoadControl.LoadingState();
        final String url, headers;
        final Descriptor descriptor;
        final String descriptorSignature;
        final boolean adjacent;
        boolean adjacentOpened;
        final List<OkHttpClient> clients = new ArrayList<>();
        VodLoadControl vod;
        final List<BilibiliMirror> mirrors = new ArrayList<>();
        final SmbDataSource.SlotTracker smbTracker = new SmbDataSource.SlotTracker();
        OkHttpClient client;
        ExoPlayer player;
        volatile Format frameFormat;
        volatile Format playingAudio;
        int reportedWidth, reportedHeight;
        float reportedFps;
        volatile float measuredFps;
        long lastMetaPtsUs = Long.MIN_VALUE;
        final long[] ptsDeltaSamples = new long[5];
        int ptsDeltaCount;
        boolean ready, firstFlat, firstPano, firstUnityRgb, firstCue, five, minute, exposedToSwitch, forceCommitted, holdingRendezvous;
        boolean endedSent;
        Boolean lastReportedSeekable;
        String lastCueText = "";
        int videoUrlIndex;
        int audioUrlIndex;
        boolean usingFallbackAudio;
        final int[] durlUrlIndices;
        int failoverAttempts;
        volatile String lastFailedTrackRole;
        volatile int lastFailedHttpCode;
        long initialSeekMs;
        long resumeMs = -1, commitAt, lastAlign;
        int alignAttempts;
        float transition, gain, speed = 1f;
        volatile long[] periodOffsetsUs;
        volatile long[] periodDurationsUs;
        volatile int activePeriodIndex;
        volatile int periodResetEpoch;
        int renderResetEpoch = -1;
        int renderPeriodIndex;
        long lastRenderRawPtsUs = -1L;

        Slot(Descriptor descriptor, String content, String session, String track, long position, int layout, String headers, boolean adjacent) {
            this.descriptor = descriptor;
            this.url = descriptor.primaryUrl();
            this.headers = headers == null ? "{}" : headers;
            this.descriptorSignature = descriptor.signature();
            this.adjacent = adjacent;
            this.durlUrlIndices = new int[descriptor.durlSegments.size()];
            this.initialSeekMs = Math.max(0L, position);
            this.input = new VideoOutput.Input(track, content, session, position, layout);
            if (descriptor.durlSegments.size() > 1) {
                int n = descriptor.durlSegments.size();
                long[] offs = new long[n];
                long[] durs = new long[n];
                long accUs = 0L;
                for (int i = 0; i < n; i++) {
                    offs[i] = accUs;
                    long segMs = Math.max(0L, descriptor.durlSegments.get(i).durationMs);
                    long segUs = segMs > 0L ? segMs * 1000L : C.TIME_UNSET;
                    durs[i] = segUs;
                    if (segUs > 0L) accUs += segUs;
                }
                this.periodOffsetsUs = offs;
                this.periodDurationsUs = durs;
            }
        }

        synchronized long toWindowPtsUs(long rawPtsUs) {
            long[] offs = this.periodOffsetsUs;
            if (offs == null || offs.length <= 1) return rawPtsUs;
            int epoch = this.periodResetEpoch;
            if (epoch != renderResetEpoch) {
                renderResetEpoch = epoch;
                renderPeriodIndex = Math.max(0, Math.min(this.activePeriodIndex, offs.length - 1));
                lastRenderRawPtsUs = -1L;
            } else {
                int mainIdx = Math.max(0, Math.min(this.activePeriodIndex, offs.length - 1));
                if (mainIdx > renderPeriodIndex) {
                    renderPeriodIndex = mainIdx;
                } else if (renderPeriodIndex + 1 < offs.length && lastRenderRawPtsUs > 1_000_000L && rawPtsUs + 1_000_000L < lastRenderRawPtsUs) {
                    long[] durs = this.periodDurationsUs;
                    long curDur = (durs != null && renderPeriodIndex < durs.length) ? durs[renderPeriodIndex] : C.TIME_UNSET;
                    if (curDur == C.TIME_UNSET || lastRenderRawPtsUs >= curDur - 1_500_000L) {
                        renderPeriodIndex++;
                    }
                }
            }
            lastRenderRawPtsUs = rawPtsUs;
            return rawPtsUs + offs[renderPeriodIndex];
        }

        void recordTrackFailure(String role, int httpCode) {
            if (role == null || role.isEmpty()) return;
            this.lastFailedTrackRole = role;
            this.lastFailedHttpCode = httpCode;
        }

        void clearTrackFailure() {
            this.lastFailedTrackRole = null;
            this.lastFailedHttpCode = 0;
        }
    }

    private volatile boolean picoPlayer;
    boolean isPicoPlayer() { return picoPlayer; }
    boolean isPicoSpaceProHardware() {
        return picoPlayer && !IsPicoEmulator() && PicoMono2StereoPipeline.isB3110Device();
    }
    public void InitializePicoPlayer(String objectName, boolean gpuDepth) {
        picoPlayer = true;
        DecodeCapabilities.setFfmpegAudioEnabled(true);
        output.enablePicoMode(gpuDepth);
        InitializePlayer(objectName);
    }
    public void InitializePlayer(String objectName) {
        warmVideoCacheAsync(context);
        main.post(() -> receiver = objectName);
    }
    private void send(Slot s, String method, String value) {
        if (s != null && (s == active || s == spare)) {
            String safeVal = value == null ? "" : value.replace('\u001f', ' ');
            UnityPlayer.UnitySendMessage(receiver, method, s.input.tag(safeVal));
        }
    }
    private Slot find(VideoOutput.Input i) {
        return active != null && active.input == i ? active : spare != null && spare.input == i ? spare : null;
    }
    private void cancelSlotCalls(Slot slot) {
        if (slot == null) return;
        for (BilibiliMirror mirror : slot.mirrors) mirror.cancel();
        slot.mirrors.clear();
        slot.smbTracker.cancelAll();
        for (OkHttpClient c : slot.clients) {
            if (c == null) continue;
            for (Call call : c.dispatcher().queuedCalls())
                if (call.request().tag(Slot.class) == slot) call.cancel();
            for (Call call : c.dispatcher().runningCalls())
                if (call.request().tag(Slot.class) == slot) call.cancel();
        }
        slot.clients.clear();
        slot.client = null;
    }
    private void release(Slot slot) {
        if (slot == null) return;
        slot.input.live = false;
        cancelSlotCalls(slot);
        if (slot.player != null) { slot.player.release(); slot.player = null; }
        output.close(slot.input);
    }
    private void clearSpare() { main.removeCallbacks(syncTick); Slot old = spare; spare = null; release(old); }
    private static float clampSpeed(float speed) {
        return Float.isFinite(speed) ? Math.max(0.25f, Math.min(3.0f, speed)) : 1f;
    }
    private void setSpeed(Slot slot, float speed) {
        if (slot == null || slot.player == null) return;
        float clamped = slot.descriptor.live ? 1f : clampSpeed(speed);
        if (slot == active) SpatialAudio.setSyncSpeed(clamped);
        if (Math.abs(slot.speed - clamped) < 0.005f) return;
        slot.speed = clamped;
        slot.player.setPlaybackParameters(new PlaybackParameters(clamped));
    }
    public void SetPlaybackSpeed(float speed) {
        float clamped = clampSpeed(speed);
        SpatialAudio.setSyncSpeed(clamped);
        output.setPlaybackSpeed(clamped);
        main.post(() -> {
            playbackSpeed = clamped;
            if (active != null) setSpeed(active, playbackSpeed);
            if (fading != null) setSpeed(fading, playbackSpeed);
            if (spare != null && spare.exposedToSwitch) syncSpare();
        });
    }
    private void setGain(Slot slot, float gain) {
        if (slot == null) return;
        slot.gain = gain;
        if (slot.player != null) slot.player.setVolume(playbackVolume * gain);
    }
    public void SetPlaybackVolume(float value) {
        main.post(() -> {
            playbackVolume = Math.max(0f, Math.min(1f, value));
            if (active != null) setGain(active, active.gain);
            if (fading != null) setGain(fading, fading.gain);
        });
    }
    private void clearFading() {
        Slot old = fading; fading = null; release(old);
        if (old != null) setGain(active, 1f);
    }
    private void clearActive() {
        main.removeCallbacks(clock); main.removeCallbacks(syncTick); clearFading(); clearSubmitted();
        Slot old = active; active = null; release(old);
    }
    public void BeginSelection(String content) {
        main.post(() -> {
            clearActive();
            if (spare != null && (!spare.adjacent || !spare.input.content.equals(content))) clearSpare();
        });
    }
    private Runnable createStopTask() {
        int oldPano = output.requestedPicoSurface(true);
        return () -> {
            if (active != null && !VodLoadControl.LoadingState.STAGE_ERROR.equals(active.loading.stage)) {
                active.loading.onIdle();
                emitLoadingTelemetry(active, true);
            }
            wantPlay = false; clearActive(); clearSpare(); pano = false; flat = true; routeVersion++;
            output.setOnDevice3D(false, true, 0f, NativeDepthPipeline.DEFAULT_CONVERGENCE);
            output.modes(false, true);
            if (picoPlayer) output.retirePicoSurface(oldPano, true);
            else output.bind(null, true);
        };
    }

    private void emitLoadingTelemetry(Slot s, boolean force) {
        if (s == null || s != active) return;
        long nowMs = SystemClock.elapsedRealtime();
        if (!s.loading.shouldEmit(nowMs, force)) return;
        send(s, "OnNativeLoadingTelemetry", s.loading.buildTelemetryJson(nowMs, s.transferMeter.snapshot(nowMs)));
    }

    private void tickLoadingTelemetry(Slot s) {
        if (s == null || s != active) return;
        int playerState = s.player != null ? s.player.getPlaybackState() : Player.STATE_IDLE;
        if (!s.loading.waiting && playerState != Player.STATE_BUFFERING
                && !s.loading.shouldEmit(SystemClock.elapsedRealtime(), false)) {
            return;
        }
        long nowMs = SystemClock.elapsedRealtime();
        VodLoadControl.TransferSnapshot xfer = s.transferMeter.snapshot(nowMs);
        long bufferedMs = s.player != null ? Math.max(0L, s.player.getTotalBufferedDuration()) : 0L;
        boolean hasVideoFormat = s.frameFormat != null || (s.player != null && s.player.getVideoFormat() != null);
        boolean timedOut = s.loading.evaluateAndUpdate(nowMs, xfer, playerState, bufferedMs, hasVideoFormat, !wantPlay);
        if (s.loading.shouldEmit(nowMs, timedOut)) {
            send(s, "OnNativeLoadingTelemetry", s.loading.buildTelemetryJson(nowMs, xfer));
        }
        if (timedOut) {
            Log.w("PlayerAPI", "loading_stall_timeout code=" + s.loading.errorCode
                + " elapsedMs=" + Math.max(0L, nowMs - s.loading.waitStartMs)
                + " totalBytes=" + xfer.totalBytes);
            failSlot(s, s.loading.errorCode);
        }
    }

    private static DataSource.Factory attachTransferMeter(DataSource.Factory base, Slot s, String trackRole) {
        if (base == null || s == null || s.transferMeter == null || trackRole == null || trackRole.isEmpty()) {
            return base;
        }
        final TransferListener meter = s.transferMeter;
        return () -> {
            DataSource ds = base.createDataSource();
            ds.addTransferListener(meter);
            return ds;
        };
    }
    public void StopSession() {
        Runnable stop = createStopTask();
        if (Looper.myLooper() == main.getLooper()) { stop.run(); return; }
        main.post(stop);
    }
    private void stopSessionSync() {
        Runnable stop = createStopTask();
        if (Looper.myLooper() == main.getLooper()) { stop.run(); return; }
        CountDownLatch stopped = new CountDownLatch(1);
        main.post(() -> { try { stop.run(); } finally { stopped.countDown(); } });
        try { stopped.await(); } catch (InterruptedException e) { Thread.currentThread().interrupt(); throw new IllegalStateException(e); }
    }
    public void Dispose() {
        disposed = true;
        if (picoPlayer) SmbConnectionPool.getInstance().closeIdle();
        if (picoPlayer) {
            output.retirePicoSurface(output.requestedPicoSurface(false), false);
            Runnable stop = createStopTask();
            main.post(() -> { try { stop.run(); } finally { output.dispose(); } });
        } else {
            stopSessionSync();
            output.dispose();
        }
    }

    public void PlayItem(String url, String content, String session, String track, String headers, int layout) {
        PlayItemAt(url, content, session, track, headers, layout, 0L);
    }
    public void PlayItemAt(String url, String content, String session, String track, String headers, int layout, long startMs) {
        Descriptor descriptor = Descriptor.fromLegacy(url, content, headers);
        startSlot(descriptor, content, session, track, headers, layout, startMs);
    }

    /** Structured JSON descriptor playback entrypoint with explicit session/track/layout tracking. */
    public void PlayDescriptorAt(String descriptorJson, String content, String session, String track, int layout, long startMs) {
        Descriptor descriptor;
        try {
            descriptor = Descriptor.fromJson(descriptorJson);
        } catch (Exception e) {
            Log.e("PlayerAPI", "Invalid descriptor JSON", e);
            main.post(() -> {
                clearActive();
                clearSpare();
                Slot temp = new Slot(Descriptor.fromLegacy("", content, "{}"), content, session, track, 0L, layout, "{}", false);
                active = temp;
                failSlot(temp, "InvalidDescriptor");
                active = null;
            });
            return;
        }
        startSlot(descriptor, content, session, track, "{}", layout, startMs);
    }

    private void startSlot(Descriptor descriptor, String content, String session, String track, String headers, int layout, long startMs) {
        long clampedStart = Math.max(0L, startMs);
        String sig = descriptor.signature();
        main.post(() -> {
            if (picoPlayer) Log.i("PicoVideo", "startMs=" + clampedStart + " replacing=" + (active != null)
                + " sameContent=" + (active != null && active.input != null && content != null && content.equals(active.input.content)));
            clearActive(); wantPlay = true; sendProgress = sendTime = true;
            // A fast swipe may commit during prepare. Keep that load in flight.
            if (spare != null && spare.adjacent && spare.adjacentOpened
                    && spare.input.requestedMs == clampedStart
                    && spare.descriptorSignature.equals(sig)
                    && spare.input.track.equals(track)
                    && spare.input.content.equals(content)
                    && spare.input.session.equals(session)) {
                active = spare; spare = null; active.input.layout = layout;
                Log.i("PlayerAPI", "adjacent_promoted ready=" + active.ready);
                output.promoteAdjacent(active.input); setGain(active, 1f); setSpeed(active, playbackSpeed);
                if (active.player != null) {
                    active.player.play();
                    output.setPlaying(active.player.isPlaying());
                    send(active, "IsLoadingStatusChangedByNative", Boolean.toString(active.player.getPlaybackState() == Player.STATE_BUFFERING));
                    send(active, "IsPlayStatusChangedByNative", Boolean.toString(active.player.isPlaying()));
                    reportSize(active);
                    reportSeekableIfKnown(active);
                    reportTextTrackAvailability(active, active.player.getCurrentTracks());
                    if (active.ready && active.player.getPlaybackState() == Player.STATE_READY) {
                        active.loading.markPromotedReady(SystemClock.elapsedRealtime());
                    } else {
                        active.loading.beginInitialOpen(SystemClock.elapsedRealtime(),
                            active.transferMeter.getTotalMediaBytes(), !wantPlay);
                    }
                } else {
                    active.loading.beginInitialOpen(SystemClock.elapsedRealtime(),
                        active.transferMeter.getTotalMediaBytes(), !wantPlay);
                }
            } else {
                clearSpare();
                active = new Slot(descriptor, content, session, track, clampedStart, layout, headers, false);
                active.loading.beginInitialOpen(SystemClock.elapsedRealtime(), 0L, !wantPlay);
                output.open(active.input, true);
            }
            emitLoadingTelemetry(active, true);
            String loggedContent = "smb".equalsIgnoreCase(descriptor.source)
                ? (!descriptor.contentKey.isEmpty() ? descriptor.contentKey : "smb:redacted")
                : content;
            Log.i("PlayerAPI", "playback_request content_id=" + loggedContent
                + " start_ms=" + clampedStart
                + " dual=" + descriptor.hasAudioTrack()
                + " durl=" + descriptor.durlSegments.size()
                + " subs=" + descriptor.subtitles.size());
            main.post(clock);
        });
    }

    public void PrepareSecondaryTrack(String url, String content, String session, String track, long at, int layout, String headers, boolean adjacent) {
        Descriptor descriptor = Descriptor.fromLegacy(url, content, headers);
        prepareSpareSlot(descriptor, content, session, track, at, layout, headers, adjacent);
    }

    /** Structured JSON descriptor secondary/prewarm entrypoint with full tracking. */
    public void PrepareSecondaryDescriptor(String descriptorJson, String content, String session, String track, long at, int layout, boolean adjacent) {
        Descriptor descriptor;
        try {
            descriptor = Descriptor.fromJson(descriptorJson);
        } catch (Exception e) {
            Log.e("PlayerAPI", "Invalid secondary descriptor JSON", e);
            return;
        }
        prepareSpareSlot(descriptor, content, session, track, at, layout, "{}", adjacent);
    }

    private void prepareSpareSlot(Descriptor descriptor, String content, String session, String track, long at, int layout, String headers, boolean adjacent) {
        long clampedAt = Math.max(0L, at);
        main.post(() -> {
            if (active == null || (!adjacent && (!active.input.content.equals(content) || !active.input.session.equals(session)))) return;
            if (adjacent && (fading != null || (spare != null && !spare.adjacent) ||
                    (!VodLoadControl.applies(descriptor.primaryUrl(), descriptor.live, descriptor.seekable)
                            && !SmbDataSource.appliesVodLoadControl(descriptor.primaryUrl(), descriptor.live, descriptor.seekable)))) return;
            clearSpare(); clearFading();
            spare = new Slot(descriptor, content, session, track, clampedAt, layout, headers, adjacent);
            if (adjacent) updateAdjacent();
            else output.open(spare.input, false);
        });
    }

    public void CancelAdjacentPreload() {
        main.post(() -> { if (spare != null && spare.adjacent) clearSpare(); });
    }

    private void updateAdjacent() {
        if (spare == null || !spare.adjacent || active == null || active.player == null) return;
        ExoPlayer current = active.player;
        long remaining = current.getDuration() - current.getCurrentPosition();
        if (VodLoadControl.canPreload(current.getPlaybackState() == Player.STATE_READY,
                current.getTotalBufferedDuration(), remaining, playbackSpeed, spare.adjacentOpened)) {
            if (!spare.adjacentOpened) {
                spare.adjacentOpened = true;
                output.open(spare.input, false);
            }
        } else if (spare.adjacentOpened && current.getPlaybackState() != Player.STATE_ENDED) {
            // Unity still owns this plan. Release speculative I/O and the decoder,
            // then wait for the full start reserve with a fresh, unopened input.
            // A late callback for the released input cannot match its replacement.
            Slot planned = spare;
            clearSpare();
            VideoOutput.Input input = planned.input;
            spare = new Slot(planned.descriptor, input.content, input.session, input.track,
                    input.requestedMs, input.layout, planned.headers, true);
        }
    }

    public void CancelSecondaryTrack() {
        main.post(() -> {
            if (spare != null && spare.exposedToSwitch) output.cancelCommit(spare.input, "switch_cancelled");
            else if (spare != null) failSlot(spare, "switch_cancelled");
        });
    }
    public void CommitTrackSwitch(String track, float duration) {
        main.post(() -> {
            if (spare == null || !spare.ready || spare.adjacent || !spare.input.track.equals(track) || active == null) return;
            spare.transition = duration; spare.commitAt = SystemClock.uptimeMillis(); spare.exposedToSwitch = true;
            spare.alignAttempts = 0; spare.forceCommitted = false; spare.holdingRendezvous = false;
            syncSpare();
            output.commit(spare.input, duration);
            main.removeCallbacks(syncTick);
            main.postDelayed(syncTick, 40);
        });
    }
    private long slotPosMs(Slot s) {
        if (s == null) return -1;
        long f = s.input.frameMs;
        if (f >= 0) return f;
        return s.player != null ? s.player.getCurrentPosition() : -1;
    }
    private void syncSpare() {
        if (active == null || spare == null || !spare.exposedToSwitch || active.player == null || spare.player == null) return;
        long now = SystemClock.uptimeMillis();
        long aMs = slotPosMs(active);
        long sMs = slotPosMs(spare);
        if (aMs < 0 || sMs < 0) return;
        long diff = sMs - aMs;
        if (!wantPlay) {
            spare.holdingRendezvous = false;
            setSpeed(spare, playbackSpeed);
            spare.player.setPlayWhenReady(false);
            if (Math.abs(diff) > 45 && spare.alignAttempts < 3 && now - spare.lastAlign > 350) {
                spare.alignAttempts++;
                spare.player.seekTo(aMs);
                spare.lastAlign = now;
            }
            return;
        }
        int spareState = spare.player.getPlaybackState();
        if (spare.holdingRendezvous) {
            if (diff > 80 && diff <= 1800) {
                setSpeed(spare, playbackSpeed);
                spare.player.setPlayWhenReady(false);
                return;
            }
            if (diff >= -70 && diff <= 80) {
                spare.holdingRendezvous = false;
                setSpeed(spare, playbackSpeed);
                spare.player.setPlayWhenReady(true);
                return;
            }
            spare.holdingRendezvous = false;
        }
        if ((diff < -350 || diff > 1400) && spareState == Player.STATE_READY && spare.alignAttempts < 3 && now - spare.lastAlign > 450) {
            spare.alignAttempts++;
            spare.lastAlign = now;
            spare.holdingRendezvous = true;
            setSpeed(spare, playbackSpeed);
            spare.player.setPlayWhenReady(false);
            spare.player.seekTo(aMs + 500);
            return;
        }
        if (diff > 260 && diff <= 1400 && !spare.player.getPlayWhenReady()) {
            spare.holdingRendezvous = true;
            setSpeed(spare, playbackSpeed);
            return;
        }
        spare.player.setPlayWhenReady(true);
        if (Math.abs(diff) <= 30) setSpeed(spare, playbackSpeed);
        else if (diff > 30) setSpeed(spare, clampSpeed(playbackSpeed * (diff > 160 ? 0.85f : 0.93f)));
        else setSpeed(spare, clampSpeed(playbackSpeed * (diff < -160 ? 1.18f : 1.08f)));
    }
    private final Runnable syncTick = new Runnable() {
        public void run() {
            if (spare == null || !spare.exposedToSwitch) return;
            syncSpare();
            main.postDelayed(this, 40);
        }
    };

    private long activeNetworkHandle() {
        try {
            android.net.ConnectivityManager manager = context.getSystemService(android.net.ConnectivityManager.class);
            android.net.Network network = manager == null ? null : manager.getActiveNetwork();
            return network == null ? 0 : network.getNetworkHandle();
        } catch (SecurityException ignored) {
            return 0;
        }
    }

    /**
     * Builds a track-scoped DataSource.Factory with per-hop OkHttp header enforcement,
     * Host/Range stripping, strict origin gating for auth headers, DefaultDataSource
     * (preserving content:// and file:// direct streaming), and per-DataSpec cache isolation.
     */
    private DataSource.Factory buildTrackDataSourceFactory(
            Slot s,
            String trackRole,
            String activeUrl,
            Map<String, String> rawHeaders,
            boolean bypassCache,
            boolean strictOriginHeaders,
            String headerScopeOrigin,
            String explicitCacheKey) {
        final Map<String, String> sanitized = ExternalLaunchParser.sanitizeHeaders(rawHeaders);
        if (SmbDataSource.isSmbUri(activeUrl)) {
            if (!picoPlayer || !"smb".equals(s.descriptor.source)) {
                throw new SecurityException("Blocked cross-source or non-PICO SMB URI");
            }
            return attachTransferMeter(SmbDataSource.createFactory(s.smbTracker, sanitized), s, trackRole);
        }
        final boolean effectiveStrict = strictOriginHeaders || ExternalLaunchParser.containsSensitiveAuthHeader(sanitized);
        final String allowedOrigin = (headerScopeOrigin != null && !headerScopeOrigin.trim().isEmpty())
            ? ExternalLaunchParser.extractOrigin(headerScopeOrigin)
            : ExternalLaunchParser.extractOrigin(activeUrl);

        OkHttpClient.Builder clientBuilder = SHARED_HTTP.newBuilder()
            .addNetworkInterceptor(chain -> {
                Request request = chain.request();
                String targetUrl = request.url().toString();
                Request.Builder next = request.newBuilder();
                for (String name : sanitized.keySet()) {
                    next.removeHeader(name);
                }
                for (Map.Entry<String, String> entry : sanitized.entrySet()) {
                    String name = entry.getKey();
                    if (ExternalLaunchParser.isHeaderAllowedForTarget(name, effectiveStrict, allowedOrigin, targetUrl)) {
                        next.header(name, entry.getValue());
                    }
                }
                return chain.proceed(next.build());
            });
        Descriptor d = s.descriptor;
        boolean audio = "audio".equals(trackRole);
        TrackSpec track = audio ? d.activeAudioTrack(s) : d.videoTrack;
        int index = audio ? s.audioUrlIndex : s.videoUrlIndex;
        BilibiliMirror mirror = null;
        if (s.vod != null && ("video".equals(trackRole) || audio) && "bilibili".equals(d.source)
                && d.contentKey.startsWith("bili:") && !d.isExternalLaunch && !effectiveStrict
                && track != null && d.durlSegments.isEmpty() && bypassCache && track.urls.size() > index + 1) {
            // Only the final result counts as a track failure. Every candidate keeps per-hop header scoping.
            mirror = new BilibiliMirror(clientBuilder.build(), track.urls, index,
                () -> audio ? 0 : s.vod.slowDemandBps, () -> s == active && wantPlay,
                track.bandwidth, audio, d.bilibiliRangeCompat, audio ? audioCdn : videoCdn, activeNetworkHandle());
            s.mirrors.add(mirror);
        }
        if (trackRole != null && !trackRole.isEmpty()) {
            clientBuilder.addInterceptor(chain -> {
                try {
                    Response response = chain.proceed(chain.request());
                    int code = response.code();
                    if (code >= 400) {
                        s.recordTrackFailure(trackRole, code);
                    }
                    return response;
                } catch (IOException ioEx) {
                    if (!chain.call().isCanceled()) {
                        s.recordTrackFailure(trackRole, 0);
                    }
                    throw ioEx;
                }
            });
        }
        if (mirror != null) clientBuilder.addInterceptor(mirror);
        if (s.descriptor.bilibiliRangeCompat && ("video".equals(trackRole) || audio)) {
            // Inside the failure tracker: a rejected probe alone is not a failed playback.
            clientBuilder.addInterceptor(new BilibiliRangeInterceptor(activeUrl));
        }
        OkHttpClient trackClient = clientBuilder.build();
        s.clients.add(trackClient);
        if (s.client == null) s.client = trackClient;

        Call.Factory taggedFactory = request ->
            trackClient.newCall(request.newBuilder().tag(Slot.class, s).build());
        OkHttpDataSource.Factory http = new OkHttpDataSource.Factory(taggedFactory);
        // Web manifests may reference arbitrary child URIs. Keep local files, assets and content providers out.
        if ("web".equals(d.source)) return attachTransferMeter(http, s, trackRole);
        DefaultDataSource.Factory upstream = new DefaultDataSource.Factory(context, http);

        HttpUrl parsed = activeUrl == null ? null : HttpUrl.parse(activeUrl);
        if (bypassCache || parsed == null || isLoopbackHost(parsed)) {
            return attachTransferMeter(upstream, s, trackRole);
        }
        // Non-blocking read on Main Looper: if SimpleCache is still warming on ABPlayerCacheWarm,
        // start playback immediately over direct network rather than stalling UI / frame submission.
        SimpleCache cache = getVideoCacheIfReady(context);
        if (cache == null) return attachTransferMeter(upstream, s, trackRole);

        // Attach transferMeter ONLY to the upstream network factory so CacheDataSource local .exo
        // cache reads never pollute network throughput or refresh the active-flow stall watchdog.
        DataSource.Factory meteredUpstream = attachTransferMeter(upstream, s, trackRole);
        final String authScope = authCacheScope(allowedOrigin, sanitized);
        final String pinnedKey = explicitCacheKey == null ? "" : explicitCacheKey.trim();
        CacheDataSource.Factory cachedFactory = new CacheDataSource.Factory()
            .setCache(cache)
            .setUpstreamDataSourceFactory(meteredUpstream)
            .setCacheKeyFactory(spec -> {
                String specId = spec.key != null ? spec.key : (spec.uri != null ? spec.uri.toString() : "");
                String base;
                if (!pinnedKey.isEmpty()) {
                    base = (spec.uri != null && spec.uri.toString().equals(activeUrl))
                        ? pinnedKey
                        : pinnedKey + "|" + specId;
                } else {
                    base = specId;
                }
                return authScope.isEmpty() ? base : base + "#auth=" + authScope;
            })
            .setFlags(CacheDataSource.FLAG_IGNORE_CACHE_ON_ERROR);

        return () -> new DataSource() {
            private final List<TransferListener> listeners = new ArrayList<>(2);
            private DataSource direct;
            private DataSource cached;
            private DataSource current;

            private DataSource getOrCreate(boolean bypass) {
                DataSource ds = bypass ? direct : cached;
                if (ds == null) {
                    ds = bypass ? meteredUpstream.createDataSource() : cachedFactory.createDataSource();
                    for (int i = 0; i < listeners.size(); i++) {
                        ds.addTransferListener(listeners.get(i));
                    }
                    if (bypass) direct = ds;
                    else cached = ds;
                }
                return ds;
            }

            @Override public void addTransferListener(TransferListener l) {
                if (l == null || listeners.contains(l)) return;
                listeners.add(l);
                if (direct != null) direct.addTransferListener(l);
                if (cached != null) cached.addTransferListener(l);
            }
            @Override public long open(DataSpec spec) throws IOException {
                boolean bypass = spec == null || spec.uri == null || !isHttpUri(spec.uri);
                if (!bypass) {
                    String specUrl = spec.uri.toString();
                    if (isLoopbackHost(specUrl)) {
                        bypass = true;
                    } else {
                        String path = spec.uri.getPath();
                        String lower = path == null ? "" : path.toLowerCase(Locale.ROOT);
                        bypass = lower.endsWith(".m3u8") || lower.endsWith(".mpd");
                    }
                }
                current = getOrCreate(bypass);
                return current.open(spec);
            }
            @Override public int read(byte[] buffer, int offset, int length) throws IOException {
                return current.read(buffer, offset, length);
            }
            @Override public Uri getUri() { return current == null ? null : current.getUri(); }
            @Override public Map<String, List<String>> getResponseHeaders() {
                return current == null ? Collections.emptyMap() : current.getResponseHeaders();
            }
            @Override public void close() throws IOException {
                if (current != null) {
                    try { current.close(); } finally { current = null; }
                }
            }
        };
    }

    private static String normalizePlayableMimeType(String mimeType) {
        String trimmed = mimeType == null ? "" : mimeType.trim();
        int semi = trimmed.indexOf(';');
        if (semi >= 0) trimmed = trimmed.substring(0, semi).trim();
        String lower = trimmed.toLowerCase(Locale.ROOT);
        if (lower.equals("application/vnd.apple.mpegurl")
                || lower.equals("application/x-mpegurl")
                || lower.equals("audio/mpegurl")
                || lower.equals("audio/x-mpegurl")
                || lower.equals("application/mpegurl")) {
            return MimeTypes.APPLICATION_M3U8;
        }
        if (lower.equals("application/dash+xml")) {
            return MimeTypes.APPLICATION_MPD;
        }
        // Only apply concrete container/manifest MIME hints; ignore wildcards and generic octet-stream.
        if (trimmed.isEmpty() || trimmed.endsWith("/*") || lower.equals("application/octet-stream")) {
            return "";
        }
        return trimmed;
    }

    private static MediaItem buildMediaItem(String url, String mimeType) {
        MediaItem.Builder b = new MediaItem.Builder().setUri(Uri.parse(url));
        String normalized = normalizePlayableMimeType(mimeType);
        if (!normalized.isEmpty()) {
            b.setMimeType(normalized);
        }
        return b.build();
    }

    private boolean isPrivateAppFile(Uri uri) {
        if (uri == null || !"file".equalsIgnoreCase(uri.getScheme())) return false;
        String rawPath = uri.getPath();
        if (ExternalLaunchParser.isRestrictedLocalFilePath(rawPath)) return true;
        try {
            String canonical = new File(rawPath).getCanonicalPath();
            if (ExternalLaunchParser.isRestrictedLocalFilePath(canonical)) return true;
            String dataDir = context.getApplicationInfo().dataDir;
            if (dataDir != null && !dataDir.isEmpty()) {
                String canonicalData = new File(dataDir).getCanonicalPath();
                if (canonical.equals(canonicalData) || canonical.startsWith(canonicalData + File.separator)) {
                    return true;
                }
            }
        } catch (Exception e) {
            return true;
        }
        return false;
    }

    private void requireSafePlayableUri(String rawUrl, String source) {
        if (rawUrl == null || rawUrl.trim().isEmpty()) {
            throw new IllegalArgumentException("Empty media URL");
        }
        Uri uri = Uri.parse(rawUrl.trim());
        String scheme = uri.getScheme();
        if (scheme == null || scheme.isEmpty()) {
            throw new IllegalArgumentException("Missing URI scheme");
        }
        if ("file".equalsIgnoreCase(scheme) && isPrivateAppFile(uri)) {
            throw new SecurityException("Blocked private file URI");
        }
        if (SmbDataSource.isSmbUri(uri)) {
            if (!picoPlayer || !"smb".equals(source) || !SmbDataSource.isValidPlayableSmbUri(uri)) {
                throw new SecurityException("Blocked invalid, non-PICO, or cross-source SMB URI");
            }
        }
    }

    private static void syncSlotPeriodMapping(Slot s, boolean resetEpoch) {
        if (s == null || s.player == null) return;
        Timeline tl = s.player.getCurrentTimeline();
        if (tl != null && !tl.isEmpty()) {
            int pCount = tl.getPeriodCount();
            if (pCount > 1) {
                long[] offs = new long[pCount];
                long[] durs = new long[pCount];
                Timeline.Period p = new Timeline.Period();
                for (int i = 0; i < pCount; i++) {
                    tl.getPeriod(i, p, false);
                    offs[i] = Math.max(0L, p.getPositionInWindowUs());
                    durs[i] = p.durationUs > 0 ? p.durationUs : C.TIME_UNSET;
                }
                s.periodOffsetsUs = offs;
                s.periodDurationsUs = durs;
            } else {
                s.periodOffsetsUs = null;
                s.periodDurationsUs = null;
            }
            s.activePeriodIndex = Math.max(0, s.player.getCurrentPeriodIndex());
        }
        if (resetEpoch) s.periodResetEpoch++;
    }

    private boolean isSubtitleUriReadable(Uri uri, String source) {
        if (uri == null) return false;
        String scheme = uri.getScheme();
        if (scheme == null || scheme.isEmpty()) return false;
        if ("http".equalsIgnoreCase(scheme) || "https".equalsIgnoreCase(scheme)) {
            String host = uri.getHost();
            return host != null && !host.isEmpty();
        }
        if ("file".equalsIgnoreCase(scheme)) {
            String path = uri.getPath();
            return path != null && !path.isEmpty() && !isPrivateAppFile(uri);
        }
        if ("content".equalsIgnoreCase(scheme)) {
            String authority = uri.getAuthority();
            return authority != null && !authority.isEmpty();
        }
        if (SmbDataSource.isSmbUri(uri)) {
            return picoPlayer && "smb".equals(source) && SmbDataSource.isValidPlayableSmbUri(uri);
        }
        return false;
    }

    private String resolveSubtitleMimeType(SubtitleSpec sub, Uri uri) {
        String mime = sub.mimeType == null ? "" : sub.mimeType.trim();
        if (mime.isEmpty()) mime = ExternalLaunchParser.inferSubtitleMimeType(sub.uri);
        if (mime.isEmpty() && sub.label != null && !sub.label.isEmpty()) {
            mime = ExternalLaunchParser.inferSubtitleMimeType(sub.label);
        }
        if (mime.isEmpty() && uri != null && "content".equalsIgnoreCase(uri.getScheme())) {
            try {
                String resolved = context.getContentResolver().getType(uri);
                if (resolved != null) {
                    String lower = resolved.toLowerCase(Locale.ROOT);
                    if (lower.contains("vtt")) mime = MimeTypes.TEXT_VTT;
                    else if (lower.contains("subrip") || lower.contains("srt")) mime = MimeTypes.APPLICATION_SUBRIP;
                    else if (lower.contains("ssa") || lower.contains("ass")) mime = MimeTypes.TEXT_SSA;
                    else if (lower.contains("ttml") || lower.contains("xml")) mime = MimeTypes.APPLICATION_TTML;
                }
            } catch (RuntimeException ignored) { }
        }
        return mime.isEmpty() ? MimeTypes.APPLICATION_SUBRIP : mime;
    }

    private MediaSource buildSlotMediaSource(Slot s) throws Exception {
        cancelSlotCalls(s);
        s.clearTrackFailure();
        Descriptor d = s.descriptor;
        MediaSource mainSource;

        if (d.isDurl()) {
            List<MediaSource> segSources = new ArrayList<>(d.durlSegments.size());
            List<Long> segDurations = new ArrayList<>(d.durlSegments.size());
            for (int i = 0; i < d.durlSegments.size(); i++) {
                TrackSpec seg = d.durlSegments.get(i);
                int idx = i < s.durlUrlIndices.length ? s.durlUrlIndices[i] : 0;
                String segUrl = seg.urlAt(idx);
                if (segUrl.isEmpty()) continue;
                requireSafePlayableUri(segUrl, d.source);
                DataSource.Factory segFactory = buildTrackDataSourceFactory(
                    s, "durl:" + i, segUrl, seg.headers,
                    d.bypassCache || seg.bypassCache,
                    seg.strictOriginHeaders, seg.headerScopeOrigin, seg.cacheKey);
                MediaSource segSource = new DefaultMediaSourceFactory(segFactory)
                    .setLoadErrorHandlingPolicy(FAST_FAILOVER_POLICY)
                    .createMediaSource(buildMediaItem(segUrl, seg.mimeType));
                segSources.add(segSource);
                segDurations.add(seg.durationMs);
            }
            if (segSources.isEmpty()) throw new IllegalArgumentException("No playable durl segment URLs");
            if (segSources.size() == 1) {
                mainSource = segSources.get(0);
            } else {
                ConcatenatingMediaSource2.Builder concat = new ConcatenatingMediaSource2.Builder();
                for (int i = 0; i < segSources.size(); i++) {
                    long durMs = segDurations.get(i);
                    concat.add(segSources.get(i), durMs > 0L ? durMs : 1000L);
                }
                mainSource = concat.build();
            }
        } else {
            if (d.videoTrack == null || d.videoTrack.urls.isEmpty()) {
                throw new IllegalArgumentException("No playable video URL");
            }
            String videoUrl = d.videoTrack.urlAt(s.videoUrlIndex);
            requireSafePlayableUri(videoUrl, d.source);
            DataSource.Factory videoFactory = buildTrackDataSourceFactory(
                s, "video", videoUrl, d.videoTrack.headers,
                d.bypassCache || d.videoTrack.bypassCache,
                d.videoTrack.strictOriginHeaders, d.videoTrack.headerScopeOrigin, d.videoTrack.cacheKey);
            MediaSource videoSource = new DefaultMediaSourceFactory(videoFactory)
                .setLoadErrorHandlingPolicy(FAST_FAILOVER_POLICY)
                .createMediaSource(buildMediaItem(videoUrl, d.videoTrack.mimeType));

            TrackSpec audioTrack = d.activeAudioTrack(s);
            if (audioTrack != null && !audioTrack.urls.isEmpty()) {
                String audioUrl = audioTrack.urlAt(s.audioUrlIndex);
                requireSafePlayableUri(audioUrl, d.source);
                DataSource.Factory audioFactory = buildTrackDataSourceFactory(
                    s, "audio", audioUrl, audioTrack.headers,
                    d.bypassCache || audioTrack.bypassCache,
                    audioTrack.strictOriginHeaders, audioTrack.headerScopeOrigin, audioTrack.cacheKey);
                MediaSource audioSource = new DefaultMediaSourceFactory(audioFactory)
                    .setLoadErrorHandlingPolicy(FAST_FAILOVER_POLICY)
                    .createMediaSource(buildMediaItem(audioUrl, audioTrack.mimeType));

                // Strip any embedded audio from the primary file so explicit dual-track audio never doubles up.
                Set<Integer> allowedVideoTypes = new HashSet<>();
                allowedVideoTypes.add(C.TRACK_TYPE_VIDEO);
                allowedVideoTypes.add(C.TRACK_TYPE_TEXT);
                MediaSource videoOnly = new FilteringMediaSource(videoSource, allowedVideoTypes);
                MediaSource audioOnly = new FilteringMediaSource(audioSource, C.TRACK_TYPE_AUDIO);

                mainSource = new MergingMediaSource(
                    /* adjustPeriodTimeOffsets= */ true,
                    /* clipDurations= */ true,
                    videoOnly,
                    audioOnly);
            } else {
                mainSource = videoSource;
            }
        }

        // Attach readable external sidecar subtitles (never failing video playback on permission/IO error).
        if (!d.subtitles.isEmpty() && d.durlSegments.size() <= 1) {
            List<MediaSource> subSources = new ArrayList<>();
            for (SubtitleSpec sub : d.subtitles) {
                if (sub == null || sub.uri == null || sub.uri.isEmpty()) continue;
                try {
                    Uri subUri = Uri.parse(sub.uri);
                    if (!isSubtitleUriReadable(subUri, d.source)) continue;
                    String subMime = resolveSubtitleMimeType(sub, subUri);
                    boolean inheritedVideoHeaders = sub.headers.isEmpty() && d.videoTrack != null;
                    Map<String, String> subHeaders = inheritedVideoHeaders
                        ? d.videoTrack.headers : sub.headers;
                    String subScopeOrigin = inheritedVideoHeaders
                        ? (!d.videoTrack.headerScopeOrigin.isEmpty()
                            ? d.videoTrack.headerScopeOrigin
                            : d.videoTrack.urlAt(s.videoUrlIndex))
                        : sub.uri;
                    DataSource.Factory subFactory = buildTrackDataSourceFactory(
                        s, null, sub.uri, subHeaders,
                        /* bypassCache= */ true,
                        /* strictOriginHeaders= */ true,
                        subScopeOrigin, "");
                    MediaItem.SubtitleConfiguration.Builder cfg = new MediaItem.SubtitleConfiguration.Builder(subUri)
                        .setMimeType(subMime)
                        .setSelectionFlags(subSources.isEmpty() ? C.SELECTION_FLAG_DEFAULT : 0);
                    if (sub.language != null && !sub.language.isEmpty()) cfg.setLanguage(sub.language);
                    if (sub.label != null && !sub.label.isEmpty()) cfg.setLabel(sub.label);
                    MediaSource subSource = new SingleSampleMediaSource.Factory(subFactory)
                        .setTreatLoadErrorsAsEndOfStream(true)
                        .createMediaSource(cfg.build(), C.TIME_UNSET);
                    subSources.add(subSource);
                } catch (Exception subEx) {
                    Log.w("PlayerAPI", "Skipping external subtitle due to error: " + subEx.getClass().getSimpleName());
                }
            }
            if (!subSources.isEmpty()) {
                MediaSource[] mergedAll = new MediaSource[1 + subSources.size()];
                mergedAll[0] = mainSource;
                for (int i = 0; i < subSources.size(); i++) mergedAll[i + 1] = subSources.get(i);
                mainSource = new MergingMediaSource(
                    /* adjustPeriodTimeOffsets= */ false,
                    /* clipDurations= */ false,
                    mergedAll);
            }
        }

        return mainSource;
    }

    private static String formatPlaybackErrorReason(Slot s, PlaybackException e) {
        if (e == null) return "UNKNOWN";
        int httpCode = 0;
        for (Throwable t = e; t != null; t = t.getCause()) {
            if (t instanceof HttpDataSource.InvalidResponseCodeException) {
                httpCode = ((HttpDataSource.InvalidResponseCodeException) t).responseCode;
                break;
            }
        }
        if (httpCode <= 0 && s != null && s.lastFailedHttpCode >= 400
                && e.errorCode >= PlaybackException.ERROR_CODE_IO_UNSPECIFIED && e.errorCode < 3000) {
            httpCode = s.lastFailedHttpCode;
        }
        String name = e.getErrorCodeName();
        return httpCode >= 400 ? ("HTTP_" + httpCode + ":" + name) : name;
    }

    private boolean tryBackupUrlFailover(Slot s, PlaybackException error) {
        if (s == null || s.player == null || s.failoverAttempts >= MAX_FAILOVER_ATTEMPTS) return false;
        Descriptor d = s.descriptor;
        if (d == null) return false;

        boolean ioOrHttp = false;
        String failedUrl = null;
        for (Throwable t = error; t != null; t = t.getCause()) {
            if (t instanceof HttpDataSource.HttpDataSourceException) {
                ioOrHttp = true;
                HttpDataSource.HttpDataSourceException httpEx = (HttpDataSource.HttpDataSourceException) t;
                if (httpEx.dataSpec != null && httpEx.dataSpec.uri != null) {
                    failedUrl = httpEx.dataSpec.uri.toString();
                }
                break;
            }
            if (t instanceof IOException) {
                ioOrHttp = true;
            }
        }
        int code = error.errorCode;
        if (!ioOrHttp && code >= PlaybackException.ERROR_CODE_IO_UNSPECIFIED && code < 3000) {
            ioOrHttp = true;
        }
        boolean audioCodecFailure = false;
        if (!d.isDurl() && !s.usingFallbackAudio && d.fallbackAudioTrack != null && !d.fallbackAudioTrack.urls.isEmpty()) {
            if (code >= 5000 && code < 6000) {
                audioCodecFailure = true;
            } else if (error instanceof androidx.media3.exoplayer.ExoPlaybackException) {
                androidx.media3.exoplayer.ExoPlaybackException exoErr = (androidx.media3.exoplayer.ExoPlaybackException) error;
                if (exoErr.type == androidx.media3.exoplayer.ExoPlaybackException.TYPE_RENDERER
                        && exoErr.rendererFormat != null
                        && exoErr.rendererFormat.sampleMimeType != null
                        && exoErr.rendererFormat.sampleMimeType.startsWith("audio/")) {
                    audioCodecFailure = true;
                }
            }
        }
        if (!ioOrHttp && !audioCodecFailure) return false;

        TrackSpec currentAudio = d.activeAudioTrack(s);
        String failedRole = audioCodecFailure ? "audio" : null;
        if (failedRole == null && failedUrl != null) {
            if (d.isDurl()) {
                for (int i = 0; i < d.durlSegments.size(); i++) {
                    int idx = i < s.durlUrlIndices.length ? s.durlUrlIndices[i] : 0;
                    if (failedUrl.equals(d.durlSegments.get(i).urlAt(idx))) {
                        failedRole = "durl:" + i;
                        break;
                    }
                }
            } else {
                if (currentAudio != null && failedUrl.equals(currentAudio.urlAt(s.audioUrlIndex))) {
                    failedRole = "audio";
                } else if (d.videoTrack != null && failedUrl.equals(d.videoTrack.urlAt(s.videoUrlIndex))) {
                    failedRole = "video";
                }
            }
        }
        if (failedRole == null) {
            failedRole = s.lastFailedTrackRole;
        }

        boolean advanced = false;
        if (d.isDurl()) {
            if (failedRole != null && failedRole.startsWith("durl:")) {
                int segIndex = -1;
                try {
                    segIndex = Integer.parseInt(failedRole.substring(5));
                } catch (NumberFormatException ignored) { }
                if (segIndex >= 0 && segIndex < d.durlSegments.size() && segIndex < s.durlUrlIndices.length) {
                    TrackSpec seg = d.durlSegments.get(segIndex);
                    if (s.durlUrlIndices[segIndex] + 1 < seg.urls.size()) {
                        s.durlUrlIndices[segIndex]++;
                        advanced = true;
                    } else {
                        return false;
                    }
                } else {
                    return false;
                }
            } else {
                for (int i = 0; i < d.durlSegments.size(); i++) {
                    TrackSpec seg = d.durlSegments.get(i);
                    if (i < s.durlUrlIndices.length && s.durlUrlIndices[i] + 1 < seg.urls.size()) {
                        s.durlUrlIndices[i]++;
                        advanced = true;
                        break;
                    }
                }
            }
        } else {
            if (audioCodecFailure) {
                s.usingFallbackAudio = true;
                s.audioUrlIndex = 0;
                advanced = true;
            } else if ("audio".equals(failedRole)) {
                if (currentAudio != null && s.audioUrlIndex + 1 < currentAudio.urls.size()) {
                    s.audioUrlIndex++;
                    advanced = true;
                } else if (!s.usingFallbackAudio && d.fallbackAudioTrack != null && !d.fallbackAudioTrack.urls.isEmpty()) {
                    s.usingFallbackAudio = true;
                    s.audioUrlIndex = 0;
                    advanced = true;
                } else {
                    return false;
                }
            } else if ("video".equals(failedRole)) {
                if (d.videoTrack != null && s.videoUrlIndex + 1 < d.videoTrack.urls.size()) {
                    s.videoUrlIndex++;
                    advanced = true;
                } else {
                    return false;
                }
            } else if (d.videoTrack != null && s.videoUrlIndex + 1 < d.videoTrack.urls.size()) {
                s.videoUrlIndex++;
                advanced = true;
            } else if (currentAudio != null && s.audioUrlIndex + 1 < currentAudio.urls.size()) {
                s.audioUrlIndex++;
                advanced = true;
            } else if (!s.usingFallbackAudio && d.fallbackAudioTrack != null && !d.fallbackAudioTrack.urls.isEmpty()) {
                s.usingFallbackAudio = true;
                s.audioUrlIndex = 0;
                advanced = true;
            }
        }
        if (!advanced) return false;

        s.failoverAttempts++;
        s.playingAudio = null;
        s.endedSent = false;
        long resumeAt = Math.max(0L, s.player.getCurrentPosition() > 0 ? s.player.getCurrentPosition() : s.initialSeekMs);
        try {
            MediaSource nextSource = buildSlotMediaSource(s);
            Log.w("PlayerAPI", "backup_url_failover attempt=" + s.failoverAttempts
                + " role=" + failedRole
                + " videoIdx=" + s.videoUrlIndex + " audioIdx=" + s.audioUrlIndex
                + " fallbackAudio=" + s.usingFallbackAudio
                + " err=" + error.getErrorCodeName());
            if (s.descriptor.live) s.player.setMediaSource(nextSource);
            else s.player.setMediaSource(nextSource, resumeAt);
            s.player.prepare();
            syncSlotPeriodMapping(s, true);
            s.player.setPlayWhenReady(s == active && wantPlay);
            s.loading.onFailoverRestart(SystemClock.elapsedRealtime());
            return true;
        } catch (Exception e) {
            Log.e("PlayerAPI", "backup_url_failover rebuild failed", e);
            return false;
        }
    }

    private void reportSeekableIfKnown(Slot s) {
        if (s != active || s.player == null) return;
        Timeline timeline = s.player.getCurrentTimeline();
        if (timeline == null || timeline.isEmpty()) return;
        int idx = s.player.getCurrentMediaItemIndex();
        if (idx < 0 || idx >= timeline.getWindowCount()) return;
        Timeline.Window window = new Timeline.Window();
        timeline.getWindow(idx, window);
        if (window.isPlaceholder) return;
        boolean actualSeekable = s.descriptor.seekable && window.isSeekable && s.player.isCurrentMediaItemSeekable();
        if (s.lastReportedSeekable == null || s.lastReportedSeekable.booleanValue() != actualSeekable) {
            s.lastReportedSeekable = actualSeekable;
            send(s, "OnSeekableChangedByNative", Boolean.toString(actualSeekable));
        }
    }

    // Media3 can report READY for audio-only playback or when none of a movie's
    // audio tracks are decodable. In either case use the desktop's compatible stream.
    private static boolean supportsPcHdrOriginal(Tracks tracks, boolean allowDv) {
        boolean video = false, hasAudio = false, audio = false;
        for (Tracks.Group group : tracks.getGroups()) {
            int type = group.getType();
            if (type == C.TRACK_TYPE_AUDIO) hasAudio = true;
            else if (type != C.TRACK_TYPE_VIDEO) continue;
            for (int i = 0; i < group.length; i++) {
                if (!group.isTrackSelected(i) || !group.isTrackSupported(i)) continue;
                if (type == C.TRACK_TYPE_AUDIO) {
                    audio = true;
                    continue;
                }
                Format f = group.getTrackFormat(i);
                boolean isDv = allowDv && "video/dolby-vision".equals(f.sampleMimeType);
                boolean isPqHlg = f.colorInfo != null && (f.colorInfo.colorTransfer == C.COLOR_TRANSFER_ST2084
                    || f.colorInfo.colorTransfer == C.COLOR_TRANSFER_HLG);
                if (!isPqHlg && !isDv) continue;
                if (!"video/hevc".equals(f.sampleMimeType) && !"video/av01".equals(f.sampleMimeType) && !isDv) continue;
                try {
                    boolean supported = DecodeCapabilities.supports(f.sampleMimeType, f.width, f.height, f.frameRate, true, f.codecs);
                    if (!supported && isDv
                            && DecodeCapabilities.isDolbyVisionProfile5Codec(f.codecs)
                            && SpatialAudioProcessor.Renderers.picoDv5StaticRestoreAllowed) {
                        supported = DecodeCapabilities.supports("video/hevc", f.width, f.height, f.frameRate, true, null);
                    }
                    video |= supported;
                } catch (RuntimeException unavailable) {
                    return false;
                }
            }
        }
        return video && (!hasAudio || audio);
    }

    private void reportTextTrackAvailability(Slot s, Tracks tracks) {
        if (s != active || tracks == null) return;
        boolean hasText = false;
        for (Tracks.Group group : tracks.getGroups()) {
            if (group.getType() == C.TRACK_TYPE_TEXT && group.length > 0) {
                hasText = true;
                break;
            }
        }
        send(s, "OnNativeSubtitleAvailable", Boolean.toString(hasText));
    }

    private void clearNativeCueText(Slot s) {
        if (s == active && s != null && !s.lastCueText.isEmpty()) {
            s.lastCueText = "";
            send(s, "OnNativeSubtitleCues", "");
        }
    }

    @Override public void inputReady(VideoOutput.Input input, Surface surface) {
        main.post(() -> {
            Slot s = find(input); if (s == null) return;
            try {
                DefaultLoadControl load = buildLoadControl(s.descriptor, s != active);
                s.vod = load instanceof VodLoadControl ? (VodLoadControl) load : null;
                s.player = new ExoPlayer.Builder(context)
                    .setLoadControl(load)
                    .setRenderersFactory(picoPlayer
                            ? new SpatialAudioProcessor.Renderers(context, true, IsPicoEmulator(), s.dynamics)
                            : SpatialAudio.renderersFactory(context, s.dynamics))
                    .build();
                if (picoPlayer) {
                    // The Android display viewport may be much smaller than the XR layer, and our binaural
                    // SpatialAudioProcessor downmixes 5.1/7.1 to stereo so multichannel tracks must not be
                    // penalized by the headset's 2ch AudioTrack capability.
                    TrackSelectionParameters currentTrackParams = s.player.getTrackSelectionParameters();
                    TrackSelectionParameters.Builder trackBuilder = currentTrackParams instanceof DefaultTrackSelector.Parameters
                            ? ((DefaultTrackSelector.Parameters) currentTrackParams).buildUpon()
                                    .setConstrainAudioChannelCountToDeviceCapabilities(false)
                            : currentTrackParams.buildUpon();
                    s.player.setTrackSelectionParameters(trackBuilder
                            .clearVideoSizeConstraints().clearViewportSizeConstraints()
                            .setForceHighestSupportedBitrate(true).build());
                    s.player.addAnalyticsListener(new androidx.media3.exoplayer.analytics.AnalyticsListener() {
                        @Override public void onAudioInputFormatChanged(EventTime time, Format format,
                                androidx.media3.exoplayer.DecoderReuseEvaluation reuse) {
                            Log.i("PicoVideo", "audioFormat=" + format.sampleMimeType + " channels=" + format.channelCount
                                + " sampleRate=" + format.sampleRate + " external=" + s.descriptor.hasAudioTrack());
                        }
                        @Override public void onAudioPositionAdvancing(EventTime time, long startMs) {
                            Log.i("PicoVideo", "audioAdvancing=true posMs=" + time.currentPlaybackPositionMs);
                        }
                        @Override public void onAudioDecoderInitialized(EventTime time, String name, long startedMs, long elapsedMs) {
                            boolean swFfmpeg = name != null && name.toLowerCase(Locale.ROOT).startsWith("ffmpeg");
                            Log.i("PicoVideo", "audioDecoderReady=" + name + " initMs=" + elapsedMs + " ffmpeg=" + swFfmpeg);
                        }
                        @Override public void onAudioTrackInitialized(EventTime time,
                                androidx.media3.exoplayer.audio.AudioSink.AudioTrackConfig config) {
                            Log.i("PicoVideo", "audioTrackRate=" + config.sampleRate + " bufferBytes=" + config.bufferSize
                                + " channelMask=" + config.channelConfig + " encoding=" + config.encoding
                                + " posMs=" + time.currentPlaybackPositionMs);
                        }
                        @Override public void onAudioUnderrun(EventTime time, int bytes, long bufferMs, long lastFeedMs) {
                            Log.w("PicoVideo", "audioUnderrun posMs=" + time.currentPlaybackPositionMs +
                                " capacityMs=" + bufferMs + " sinceFeedMs=" + lastFeedMs +
                                " bufferedMs=" + time.totalBufferedDurationMs + " syncDelayMs=" + SpatialAudio.syncDelayMs);
                        }
                        @Override public void onAudioSinkError(EventTime time, Exception error) {
                            Log.w("PicoVideo", "audioSinkError=" + error.getClass().getSimpleName() + " posMs=" + time.currentPlaybackPositionMs);
                        }
                        @Override public void onAudioCodecError(EventTime time, Exception error) {
                            Log.w("PicoVideo", "audioCodecError=" + error.getClass().getSimpleName() + " posMs=" + time.currentPlaybackPositionMs);
                        }
                        @Override public void onVideoCodecError(EventTime time, Exception error) {
                            Log.w("PicoVideo", "videoCodecError=" + error.getClass().getSimpleName() + " posMs=" + time.currentPlaybackPositionMs);
                        }
                        @Override public void onVideoDecoderInitialized(EventTime time, String name, long startedMs, long elapsedMs) {
                            input.currentDecoderName = name != null ? name : "";
                            Log.i("PicoVideo", "decoderReady=" + name + " initMs=" + elapsedMs);
                        }
                        @Override public void onVideoDecoderReleased(EventTime time, String name) {
                            if (name != null && name.equals(input.currentDecoderName)) {
                                input.currentDecoderName = "pending";
                            }
                        }
                        @Override public void onDroppedVideoFrames(EventTime time, int count, long elapsedMs) {
                            input.decoderDrops += count;
                            Log.w("PicoVideo", "decoderDrops=" + count + " elapsedMs=" + elapsedMs);
                        }
                    });
                }
                s.player.setSeekParameters(SeekParameters.DEFAULT);
                s.player.setVideoSurface(surface);
                s.player.setVideoFrameMetadataListener((pts, release, format, codec) -> {
                    Format prevFmt = s.frameFormat;
                    boolean sizeChanged = prevFmt != null && format.width > 0 && format.height > 0
                            && (prevFmt.width != format.width || prevFmt.height != format.height);
                    boolean formatFpsChanged = prevFmt != null && Float.compare(prevFmt.frameRate, format.frameRate) != 0;
                    if (format.width > 0 && format.height > 0) {
                        input.width = format.width; input.height = format.height; input.pixelRatio = format.pixelWidthHeightRatio;
                    }
                    if (sizeChanged || formatFpsChanged) {
                        s.measuredFps = 0f;
                        s.ptsDeltaCount = 0;
                        s.lastMetaPtsUs = Long.MIN_VALUE;
                        if (!isTrustedHeaderFrameRate(format.frameRate)) {
                            input.frameRate = 0f;
                        }
                    }
                    if (isTrustedHeaderFrameRate(format.frameRate)) {
                        if (input.frameRate != format.frameRate) {
                            input.frameRate = format.frameRate;
                            main.post(() -> {
                                if (s == active) {
                                    reportDimensions(s);
                                    output.onActiveSizeChanged();
                                }
                            });
                        }
                    } else if (s.measuredFps > 0f) {
                        input.frameRate = s.measuredFps;
                    } else {
                        float codecFps = 0f;
                        if (codec != null && codec.containsKey(android.media.MediaFormat.KEY_FRAME_RATE)) {
                            try {
                                codecFps = codec.getFloat(android.media.MediaFormat.KEY_FRAME_RATE);
                            } catch (ClassCastException ignored) {
                                try {
                                    codecFps = codec.getInteger(android.media.MediaFormat.KEY_FRAME_RATE);
                                } catch (RuntimeException ignored2) {}
                            } catch (RuntimeException ignored) {}
                        }
                        if (isTrustedHeaderFrameRate(codecFps)) {
                            s.measuredFps = codecFps;
                            input.frameRate = codecFps;
                            main.post(() -> {
                                if (s == active) {
                                    reportDimensions(s);
                                    output.onActiveSizeChanged();
                                }
                            });
                        } else if (pts >= 0L) {
                            // Measure exact stream FPS from media PTS deltas (immune to pause, speed, and display drops).
                            if (s.lastMetaPtsUs != Long.MIN_VALUE && s.ptsDeltaCount < s.ptsDeltaSamples.length) {
                                long dtUs = pts - s.lastMetaPtsUs;
                                if (dtUs >= 4_200L && dtUs <= 125_000L) {
                                    s.ptsDeltaSamples[s.ptsDeltaCount++] = dtUs;
                                    if (s.ptsDeltaCount >= s.ptsDeltaSamples.length) {
                                        for (int a = 1; a < s.ptsDeltaSamples.length; a++) {
                                            long key = s.ptsDeltaSamples[a];
                                            int b = a - 1;
                                            while (b >= 0 && s.ptsDeltaSamples[b] > key) {
                                                s.ptsDeltaSamples[b + 1] = s.ptsDeltaSamples[b];
                                                b--;
                                            }
                                            s.ptsDeltaSamples[b + 1] = key;
                                        }
                                        long medianUs = s.ptsDeltaSamples[s.ptsDeltaSamples.length / 2];
                                        float est = Math.round((1_000_000.0 / medianUs) * 100.0) / 100.0f;
                                        if (est > 0.5f && est <= 240f && Float.isFinite(est)) {
                                            s.measuredFps = est;
                                            input.frameRate = est;
                                            main.post(() -> {
                                                if (s == active) {
                                                    reportDimensions(s);
                                                    output.onActiveSizeChanged();
                                                }
                                            });
                                        } else {
                                            s.ptsDeltaCount = 0;
                                        }
                                    }
                                }
                            }
                            s.lastMetaPtsUs = pts;
                        }
                    }
                    int cs = format.colorInfo != null ? format.colorInfo.colorSpace : -1;
                    String mime = format.sampleMimeType != null ? format.sampleMimeType : "";
                    String codecsStr = format.codecs != null ? format.codecs : "";
                    int codecStd = picoPlayer && codec != null && codec.containsKey(android.media.MediaFormat.KEY_COLOR_STANDARD)
                            ? codec.getInteger(android.media.MediaFormat.KEY_COLOR_STANDARD) : -1;
                    s.frameFormat = format;
                    int source = format.colorInfo != null ? format.colorInfo.colorTransfer : -1;
                    int output = picoPlayer && codec != null && codec.containsKey(android.media.MediaFormat.KEY_COLOR_TRANSFER)
                            ? codec.getInteger(android.media.MediaFormat.KEY_COLOR_TRANSFER) : -1;
                    input.metadata(release, s.toWindowPtsUs(pts), source, output, mime, codecsStr, cs, codecStd, input.currentDecoderName);
                });
                s.player.addListener(new Player.Listener() {
                    @Override public void onPlayerError(PlaybackException e) {
                        Format vf = s.player != null ? s.player.getVideoFormat() : null;
                        String fmtInfo = vf == null ? "none" : (
                            (vf.sampleMimeType != null ? vf.sampleMimeType : "")
                            + " codecs=" + (vf.codecs != null ? vf.codecs : "")
                            + " " + vf.width + "x" + vf.height + "@" + vf.frameRate
                            + (vf.colorInfo != null ? " color=" + vf.colorInfo.toLogString() : "")
                        );
                        StringBuilder causes = new StringBuilder();
                        int depth = 0;
                        for (Throwable t = e; t != null && depth < 6; t = t.getCause(), depth++) {
                            if (causes.length() > 0) causes.append("->");
                            causes.append(t.getClass().getSimpleName());
                        }
                        // Never log raw Throwable message/stack (Media3 parsers may echo signed playlist URI lines).
                        Log.e("PlayerAPI", "player_error slot=" + (s == active ? "active" : "bg")
                            + " reason=" + formatPlaybackErrorReason(s, e)
                            + " code=" + e.errorCode
                            + " failover=" + s.failoverAttempts
                            + " videoIdx=" + s.videoUrlIndex + " audioIdx=" + s.audioUrlIndex
                            + " fmt=[" + fmtInfo + "]"
                            + " causes=[" + causes + "]");
                        if (!tryBackupUrlFailover(s, e)) {
                            String reason = formatPlaybackErrorReason(s, e);
                            if (s == active) {
                                int httpCode = 0;
                                for (Throwable t = e; t != null; t = t.getCause()) {
                                    if (t instanceof HttpDataSource.InvalidResponseCodeException) {
                                        httpCode = ((HttpDataSource.InvalidResponseCodeException) t).responseCode;
                                        break;
                                    }
                                }
                                if (httpCode <= 0 && s.lastFailedHttpCode >= 400
                                        && e.errorCode >= PlaybackException.ERROR_CODE_IO_UNSPECIFIED && e.errorCode < 3000) {
                                    httpCode = s.lastFailedHttpCode;
                                }
                                String[] classified = VodLoadControl.LoadingState.classifyError(e, e.errorCode, httpCode);
                                s.loading.onError(reason, classified[0], classified[1]);
                                emitLoadingTelemetry(s, true);
                            }
                            failSlot(s, reason);
                        }
                    }
                    @Override public void onVideoSizeChanged(VideoSize size) {
                        if (size.width <= 0 || size.height <= 0) return;
                        input.width = size.width; input.height = size.height; input.pixelRatio = size.pixelWidthHeightRatio;
                        if (s == active) {
                            reportSize(s);
                            output.onActiveSizeChanged();
                        }
                    }
                    @Override public void onTracksChanged(Tracks tracks) {
                        syncSlotPeriodMapping(s, false);
                        if (s == active) {
                            reportSize(s);
                            reportTextTrackAvailability(s, tracks);
                            reportSeekableIfKnown(s);
                        }
                    }
                    @Override public void onPositionDiscontinuity(Player.PositionInfo oldPos, Player.PositionInfo newPos, int reason) {
                        if (picoPlayer && s == active) Log.i("PicoVideo", "discontinuity=" + reason
                            + " oldMs=" + oldPos.positionMs + " newMs=" + newPos.positionMs);
                        syncSlotPeriodMapping(s, reason != Player.DISCONTINUITY_REASON_AUTO_TRANSITION);
                    }
                    @Override public void onCues(CueGroup cueGroup) {
                        if (s != active) return;
                        StringBuilder sb = new StringBuilder();
                        if (cueGroup != null && cueGroup.cues != null) {
                            for (int i = 0; i < cueGroup.cues.size(); i++) {
                                Cue cue = cueGroup.cues.get(i);
                                if (cue != null && cue.text != null) {
                                    String line = cue.text.toString().trim();
                                    if (!line.isEmpty()) {
                                        if (sb.length() > 0) sb.append('\n');
                                        sb.append(line);
                                    }
                                }
                            }
                        }
                        String text = sb.toString();
                        if (!text.equals(s.lastCueText)) {
                            s.lastCueText = text;
                            if (picoPlayer && !s.firstCue && !text.isEmpty()) {
                                s.firstCue = true;
                                Log.i("PicoVideo", "subtitleCue=true");
                            }
                            send(s, "OnNativeSubtitleCues", text);
                        }
                    }
                    @Override public void onIsPlayingChanged(boolean value) {
                        if (s == active) {
                            if (picoPlayer) Log.i("PicoVideo", "playing=" + value + " want=" + wantPlay
                                + " progressClock=" + sendTime);
                            output.setPlaying(value);
                            send(s, "IsPlayStatusChangedByNative", Boolean.toString(value));
                        }
                    }
                    @Override public void onPlaybackStateChanged(int state) {
                        if (state == Player.STATE_READY && picoPlayer && s.descriptor.picoHdrOriginal
                                && s.player != null && !supportsPcHdrOriginal(s.player.getCurrentTracks(), isPicoSpaceProHardware())) {
                            failSlot(s, "PICO_HDR_TRACK_UNSUPPORTED");
                            return;
                        }
                        if (s.input != null) {
                            if (state == Player.STATE_READY) s.input.onPlayerReady();
                            else s.input.setPlayerBuffering(state == Player.STATE_BUFFERING);
                        }
                        if (s != active) return;
                        if (picoPlayer && s.player != null) Log.i("PicoVideo", "mediaState=" + state
                            + " posMs=" + s.player.getCurrentPosition() + " bufferMs=" + s.player.getTotalBufferedDuration()
                            + " ready=" + s.player.getPlayWhenReady() + " suppressed=" + s.player.getPlaybackSuppressionReason());
                        send(s, "IsLoadingStatusChangedByNative", Boolean.toString(state == Player.STATE_BUFFERING));
                        long nowMs = SystemClock.elapsedRealtime();
                        if (state == Player.STATE_BUFFERING) {
                            s.loading.onBuffering(nowMs, s.transferMeter.getTotalMediaBytes(), !wantPlay);
                            emitLoadingTelemetry(s, false);
                        } else if (state == Player.STATE_READY) {
                            s.endedSent = false;
                            reportSeekableIfKnown(s);
                            s.loading.onPlayerReady(nowMs);
                            emitLoadingTelemetry(s, false);
                        } else if (state == Player.STATE_ENDED) {
                            s.loading.onIdle();
                            emitLoadingTelemetry(s, false);
                            if (!s.endedSent) {
                                s.endedSent = true;
                                send(s, "OnPlaybackEnded", "");
                            }
                        }
                    }
                    @Override public void onTimelineChanged(Timeline timeline, int reason) {
                        syncSlotPeriodMapping(s, false);
                        if (s == active) reportSeekableIfKnown(s);
                        if (s.player == null) return;
                        long targetMs = s.initialSeekMs;
                        if (targetMs <= 0 || s.player.getDuration() <= targetMs) return;
                        if (s == spare && !s.ready && Math.abs(s.player.getCurrentPosition() - targetMs) > 150) {
                            s.player.seekTo(targetMs);
                            syncSlotPeriodMapping(s, true);
                        } else if (s == active && s.player.getCurrentPosition() < targetMs - 1000) {
                            // Progressive EVENT HLS can reach targetMs only after early frames at t=0 rendered.
                            s.initialSeekMs = 0L;
                            s.player.seekTo(targetMs);
                            syncSlotPeriodMapping(s, true);
                        }
                    }
                });
                setGain(s, s == active ? 1f : 0f);
                if (!(s == spare && s.adjacent) && Math.abs(playbackSpeed - 1f) >= 0.005f) {
                    setSpeed(s, playbackSpeed);
                }
                MediaSource mediaSource = buildSlotMediaSource(s);
                // Zero is the beginning of a sliding HLS window, not the live edge.
                if (s.descriptor.live) s.player.setMediaSource(mediaSource);
                else s.player.setMediaSource(mediaSource, s.initialSeekMs);
                s.player.setPlayWhenReady(s == active && wantPlay);
                s.player.prepare();
                syncSlotPeriodMapping(s, true);
            } catch (Exception e) {
                Log.e("PlayerAPI", "inputReady setup failed", e);
                failSlot(s, e.getClass().getSimpleName());
            }
        });
    }

    private void failSlot(Slot s, String reason) {
        if (s == null) return;
        if (s == spare) {
            if (!s.adjacent) send(s, "OnSecondaryTrackFailed", reason);
            clearSpare();
        } else if (s == active) {
            if (!VodLoadControl.LoadingState.STAGE_ERROR.equals(s.loading.stage)) {
                String[] classified = VodLoadControl.LoadingState.classifyReasonCode(reason);
                s.loading.onError(reason, classified[0], classified[1]);
                emitLoadingTelemetry(s, true);
            }
            clearFading();
            send(s, "OnTrackedPlaybackError", reason);
        }
    }
    @Override public void failed(VideoOutput.Input i, String reason) { main.post(() -> failSlot(find(i), reason)); }
    @Override public void prepared(VideoOutput.Input i) {
        main.post(() -> {
            if (spare == null || spare.input != i || spare.ready) return;
            spare.ready = true;
            if (spare.adjacent) Log.i("PlayerAPI", "adjacent_first_frame");
            else send(spare, "OnSecondaryTrackReady", Long.toString(slotPosMs(spare)));
        });
    }
    @Override public void presented(VideoOutput.Input i, boolean spherical, long pts, boolean switched) {
        main.post(() -> handlePresented(i, spherical, false, pts, switched));
    }
    @Override public void presentedUnityRgb(VideoOutput.Input i, long pts, boolean switched) {
        main.post(() -> handlePresented(i, false, true, pts, switched));
    }
    @Override public void swapVideoSurface(VideoOutput.Input input, Surface surface, boolean mono2Stereo) {
        main.post(() -> {
            Slot s = find(input);
            if (s == null || !input.live) return;
            if (s.player == null || surface == null || !surface.isValid()) {
                output.onSurfaceSwapFailed(input, surface, mono2Stereo);
                failSlot(s, "SURFACE_SWAP_INVALID");
                return;
            }
            try {
                s.player.setVideoSurface(surface);
                if (picoPlayer) {
                    Log.i("PicoVideo", "swapVideoSurface mono2Stereo=" + mono2Stereo
                        + " playing=" + s.player.isPlaying() + " state=" + s.player.getPlaybackState());
                }
                if (!s.player.isPlaying() && s.player.getPlaybackState() == Player.STATE_READY
                        && s.descriptor.seekable && s.player.isCurrentMediaItemSeekable()) {
                    long pos = s.player.getCurrentPosition();
                    if (pos >= 0L) {
                        s.player.seekTo(pos);
                    }
                }
            } catch (RuntimeException e) {
                Log.e("PlayerAPI", "swapVideoSurface failed", e);
                output.onSurfaceSwapFailed(input, surface, mono2Stereo);
                failSlot(s, "SURFACE_SWAP_FAILED");
            }
        });
    }
    @Override public void nudgeSurfaceRestore(VideoOutput.Input input) {
        main.post(() -> {
            Slot s = find(input);
            if (s == null || s.player == null || !input.live) return;
            try {
                if (!s.player.isPlaying() && s.player.getPlaybackState() == Player.STATE_READY
                        && s.descriptor.seekable && s.player.isCurrentMediaItemSeekable()) {
                    long pos = s.player.getCurrentPosition();
                    if (pos >= 0L) s.player.seekTo(pos);
                }
            } catch (RuntimeException e) {
                Log.w("PlayerAPI", "nudgeSurfaceRestore failed", e);
            }
        });
    }
    @Override public void depthStateChanged(VideoOutput.Input owner, String state, String backend, String profile, String detail) {
        main.post(() -> {
            // The decoder may have changed since the GL thread queued this result.
            if (owner == null || !owner.live || active == null || active.input != owner ||
                    receiver == null || receiver.isEmpty()) return;
            String msg = (state == null ? "" : state) + "|" + (backend == null ? "" : backend)
                + "|" + (profile == null ? "" : profile) + "|" + (detail == null ? "" : detail);
            msg = msg.replace('\u001f', ' ');
            String payload = owner.tag(msg);
            UnityPlayer.UnitySendMessage(receiver, "OnNativeDepthStateChanged", payload);
        });
    }
    @Override public void flatStereoPackingReady(int epoch) {
        main.post(() -> {
            if (receiver == null || receiver.isEmpty()) return;
            UnityPlayer.UnitySendMessage(receiver, "OnFlatStereoPackingReady", Integer.toString(epoch));
        });
    }
    private int chromaConfigEpoch = 0;
    private int latestChromaMode = 0;
    private int rvmConfigEpoch = 0;
    private boolean latestRvmEnabled = false;

    @Override public void chromaKeyFailed(String reason, int epoch) {
        main.post(() -> {
            if (disposed || epoch != chromaConfigEpoch || latestChromaMode == 0
                    || receiver == null || receiver.isEmpty()) return;
            latestChromaMode = 0;
            UnityPlayer.UnitySendMessage(receiver, "OnChromaKeyShaderFailed", reason == null ? "" : reason);
        });
    }

    @Override public void rvmStateChanged(int epoch, String state, int tier, float progress,
                                          String backend, float inferMs, int audioDelayMs, String detail) {
        boolean maskReady = output.hasRvmMaskOnGl();
        main.post(() -> {
            if (disposed || epoch != rvmConfigEpoch || receiver == null || receiver.isEmpty()) return;
            if ("off".equals(state) || "error".equals(state)) {
                latestRvmEnabled = false;
            }
            String safeBackend = backend != null ? backend.replace('|', ' ').replace('\u001f', ' ') : "None";
            String safeDetail = detail != null ? detail.replace('|', ' ').replace('\u001f', ' ') : "";
            String payload = String.format(java.util.Locale.US, "%s|%d|%.3f|%s|%.2f|%d|%s|%d|%d",
                state != null ? state : "off", tier, progress, safeBackend, inferMs, audioDelayMs, safeDetail, epoch, maskReady ? 1 : 0);
            UnityPlayer.UnitySendMessage(receiver, "OnNativeRvmStateChanged", payload);
        });
    }

    @Override public void rvmShaderFailed(String reason, int epoch) {
        main.post(() -> {
            if (disposed || epoch != rvmConfigEpoch || !latestRvmEnabled
                    || receiver == null || receiver.isEmpty()) return;
            latestRvmEnabled = false;
            UnityPlayer.UnitySendMessage(receiver, "OnRvmShaderFailed", reason == null ? "" : reason);
        });
    }
    private void handlePresented(VideoOutput.Input i, boolean spherical, boolean unityOnly, long pts, boolean switched) {
            if (switched && spare != null && spare.input == i) {
                main.removeCallbacks(syncTick);
                clearFading(); fading = active; active = spare; spare = null; active.exposedToSwitch = false; active.holdingRendezvous = false;
                setSpeed(active, playbackSpeed);
                if (active.player != null) active.player.setPlayWhenReady(wantPlay);
                send(active, "OnTrackSwitchCommitted", i.layout + "," + i.aspect() + "," + pts);
                rampAudio(fading, active, -1, Math.max(32, (long) (active.transition * 1000)));
                reportSize(active);
                reportSeekableIfKnown(active);
                if (picoPlayer && active.input != null) {
                    // Deliver committed track color metadata synchronously on main thread before the next frame,
                    // then re-confirm on the GL thread so Unity immediately reconciles the compositor surface.
                    int cCode = active.input.effectiveColorTransferCode();
                    int cDvMode = active.input.dvProfile5 ? active.input.dv5InputMode : 0;
                    String cPayload = cCode + "," + active.input.colorSpace + "," + Integer.toHexString(active.input.dataSpace)
                        + "," + cDvMode + "," + active.input.sourceTransfer + "," + active.input.codecTransfer;
                    send(active, "OnPicoVideoColorInfo", cPayload);
                    output.resendActiveColorInfo(active.input);
                }
                boolean hadOldCue = fading != null && !fading.lastCueText.isEmpty();
                if (fading != null) fading.lastCueText = "";
                if (hadOldCue || !active.lastCueText.isEmpty()) {
                    active.lastCueText = "";
                    send(active, "OnNativeSubtitleCues", "");
                }
                if (active.player != null) {
                    reportTextTrackAvailability(active, active.player.getCurrentTracks());
                    boolean playingNow = active.player.isPlaying();
                    output.setPlaying(playingNow);
                    send(active, "IsPlayStatusChangedByNative", Boolean.toString(playingNow));
                    send(active, "IsLoadingStatusChangedByNative",
                        Boolean.toString(active.player.getPlaybackState() == Player.STATE_BUFFERING));
                }
                int promotedState = active.player != null ? active.player.getPlaybackState() : Player.STATE_BUFFERING;
                active.loading.onPromotedActive(
                    SystemClock.elapsedRealtime(),
                    active.transferMeter.getTotalMediaBytes(),
                    promotedState,
                    !wantPlay);
                emitLoadingTelemetry(active, true);
            }
            Slot s = active; if (s == null || s.input != i) return;
            if (!spherical && !unityOnly && !s.firstFlat && !pano) {
                s.firstFlat = true;
                if (s.initialSeekMs <= 0L || pts >= s.initialSeekMs - 1500L) s.initialSeekMs = 0L;
                send(s, "OnTrackedFlatFrame", Long.toString(pts));
            }
            if (unityOnly && !s.firstUnityRgb && !pano) {
                s.firstUnityRgb = true;
                if (s.initialSeekMs <= 0L || pts >= s.initialSeekMs - 1500L) s.initialSeekMs = 0L;
                send(s, "OnTrackedUnityFrame", Long.toString(pts));
            }
            if (spherical && !s.firstPano && pano) {
                s.firstPano = true;
                if (s.initialSeekMs <= 0L || pts >= s.initialSeekMs - 1500L) s.initialSeekMs = 0L;
                send(s, "OnPanoModeEnabled", Integer.toString(routeVersion));
            }
            if (s.resumeMs >= 0 && s.player != null && s.player.getDuration() > 0 && Math.abs(pts - s.resumeMs) <= 250) {
                s.resumeMs = -1;
                send(s, "OnResumeSeekFrameRendered", Double.toString((double) pts / s.player.getDuration()));
            }
            boolean isBuffering = s.player != null && s.player.getPlaybackState() == Player.STATE_BUFFERING;
            s.loading.onFramePresented(SystemClock.elapsedRealtime(), isBuffering);
            emitLoadingTelemetry(s, false);
    }
    private void rampAudio(Slot old, Slot next, long start, long duration) {
        if (old == null || old != fading || next == null || next != active) return;
        long now = SystemClock.uptimeMillis();
        if (start < 0 && wantPlay && next.player != null && !next.player.isPlaying() && next.player.getPlaybackState() == Player.STATE_BUFFERING) {
            main.postDelayed(() -> rampAudio(old, next, -1, duration), 12);
            return;
        }
        long fadeStart = start < 0 ? now : start;
        float t = Math.min(1f, (float) (now - fadeStart) / duration);
        setGain(old, 1f - t); setGain(next, t);
        if (t >= 1) clearFading(); else main.postDelayed(() -> rampAudio(old, next, fadeStart, duration), 12);
    }
    private final Runnable clock = new Runnable() {
        public void run() {
            Slot s = active; if (s == null) return;
            tickLoadingTelemetry(s);
            if (active != s) return;
            if (s.player != null) {
                if (picoPlayer && s.player.isPlaying()) s.playingAudio = s.player.getAudioFormat();
                // Also catches an adaptive change of frame rate without a size change.
                reportDimensions(s);
                long pos = s.player.getCurrentPosition(), length = s.player.getDuration();
                if (length > 0) {
                    if (sendTime) send(s, "UpdateVideoTime", pos + "/" + length);
                    if (sendProgress) send(s, "UpdateVideoProgressSliderValue", Double.toString((double) pos / length));
                }
                if (!s.five && pos >= 5000) { s.five = true; send(s, "OnPlayedFiveSeconds", ""); }
                if (!s.minute && pos >= 60000) { s.minute = true; send(s, "OnPlayedOneMinute", ""); }
                updateAdjacent();
                if (spare != null && spare.exposedToSwitch) {
                    long now = SystemClock.uptimeMillis();
                    if (now - spare.commitAt > 12000) output.cancelCommit(spare.input, "switch_alignment_timeout");
                    else if (!spare.forceCommitted && spare.ready && now - spare.commitAt > 3500) {
                        spare.forceCommitted = true;
                        spare.holdingRendezvous = false;
                        setSpeed(spare, playbackSpeed);
                        if (spare.player != null) spare.player.setPlayWhenReady(wantPlay);
                        output.forceCommit(spare.input);
                    }
                }
            }
            main.postDelayed(this, 150);
        }
    };
    static final float MIN_TRUSTED_HEADER_FPS = 5f;
    static boolean isTrustedHeaderFrameRate(float fps) {
        return Float.isFinite(fps) && fps >= MIN_TRUSTED_HEADER_FPS && fps <= 240f;
    }
    private void reportDimensions(Slot s) {
        int width = s.input.width, height = s.input.height;
        if (width <= 0 || height <= 0) return;
        // The render thread supplies the format of a real video frame. Do not use the
        // maximum supported track or a frame count affected by pause, speed and drops.
        Format frame = s.frameFormat;
        float rawHeaderFps = frame != null && frame.frameRate > 0f && Float.isFinite(frame.frameRate) &&
                (frame.width <= 0 || (frame.width == width && frame.height == height)) ? frame.frameRate : 0f;
        float fps = isTrustedHeaderFrameRate(rawHeaderFps) ? rawHeaderFps : 0f;
        if (fps <= 0f && s.measuredFps > 0f && Float.isFinite(s.measuredFps)) {
            fps = s.measuredFps;
        }
        if (fps <= 0f && rawHeaderFps > 0f) {
            fps = rawHeaderFps;
        }
        if (width == s.reportedWidth && height == s.reportedHeight && fps == s.reportedFps) return;
        s.reportedWidth = width;
        s.reportedHeight = height;
        s.reportedFps = fps;
        if (picoPlayer && s == active) {
            int eyeW = Math.max(1, width / (s.input.layout == 1 ? 2 : 1));
            int eyeH = Math.max(1, height / (s.input.layout == 2 ? 2 : 1));
            send(s, "OnPicoSourceHeight", eyeW + "x" + eyeH);
        }
        send(s, "OnVideoDimensionsChanged", width + "x" + height + "@" + fps);
    }
    private void reportSize(Slot s) {
        if (s == null || s.input.width <= 0 || s.input.height <= 0) return;
        VideoOutput.Input i = s.input;
        Log.i("PlayerAPI", "onVideoSizeChanged called videoWidth: " + i.width + " videoHeight: " + i.height);
        send(s, "AspectRatioChangedByNative", Float.toString(i.aspect()));
        if (picoPlayer && s == active) {
            int eyeW = Math.max(1, i.width / (i.layout == 1 ? 2 : 1));
            int eyeH = Math.max(1, i.height / (i.layout == 2 ? 2 : 1));
            send(s, "OnPicoSourceHeight", eyeW + "x" + eyeH);
        }
        reportDimensions(s);
        int edge = Math.min(i.width / (i.layout == 1 ? 2 : 1), i.height / (i.layout == 2 ? 2 : 1)), bitrate = 0;
        if (s.player != null) {
            for (Tracks.Group group : s.player.getCurrentTracks().getGroups()) {
                if (group.getType() != C.TRACK_TYPE_VIDEO) continue;
                for (int n = 0; n < group.length; n++) {
                    if (!group.isTrackSupported(n)) continue;
                    Format f = group.getTrackFormat(n);
                    edge = Math.max(edge, Math.min(f.width / (i.layout == 1 ? 2 : 1), f.height / (i.layout == 2 ? 2 : 1)));
                    bitrate = Math.max(bitrate, f.bitrate);
                }
            }
        }
        send(s, "OnVideoHighestResolutionChanged", Integer.toString(edge));
        send(s, "OnVideoHighestBitrateChanged", Integer.toString(bitrate));
    }
    private void playing(boolean value) {
        main.post(() -> {
            if (value && !wantPlay && active != null && active.player != null && active.descriptor.live)
                active.player.seekToDefaultPosition();
            wantPlay = value;
            if (active != null) {
                active.loading.onPausedChanged(!value, SystemClock.elapsedRealtime());
                emitLoadingTelemetry(active, false);
            }
            if (active != null && active.player != null) active.player.setPlayWhenReady(value);
            if (fading != null && fading.player != null) fading.player.setPlayWhenReady(value);
            if (spare != null && spare.exposedToSwitch) {
                if (!value) {
                    spare.holdingRendezvous = false;
                    setSpeed(spare, playbackSpeed);
                    if (spare.player != null) spare.player.setPlayWhenReady(false);
                } else {
                    syncSpare();
                }
            }
        });
    }
    public void Play() { playing(true); }
    public void Pause() { playing(false); }

    private void restartUnseekableFromStart(Slot s) {
        if (s == null || s.player == null) return;
        try {
            s.initialSeekMs = 0L;
            s.endedSent = false;
            clearNativeCueText(s);
            MediaSource restarted = buildSlotMediaSource(s);
            int generation = s.input.beginSeek(0L);
            output.bumpGeneration();
            s.player.setMediaSource(restarted, 0L);
            markRendererSeek(s, generation);
            s.player.prepare();
            s.player.setPlayWhenReady(wantPlay);
            s.loading.beginSeek(SystemClock.elapsedRealtime(), s.transferMeter.getTotalMediaBytes(), !wantPlay);
            emitLoadingTelemetry(s, true);
        } catch (Exception e) {
            failSlot(s, e.getClass().getSimpleName());
        }
    }

    private void retargetSpareOnSeek(long pos) {
        if (spare == null || spare.adjacent || !spare.descriptor.seekable) return;
        spare.initialSeekMs = pos;
        spare.input.retargetRequestedMs(pos);
        if (spare.exposedToSwitch) {
            syncSpare();
            return;
        }
        if (spare.player != null) {
            spare.player.seekTo(pos);
            syncSlotPeriodMapping(spare, true);
        }
    }

    // This message runs behind the seek on the same playback thread as the frame metadata listener.
    private static void markRendererSeek(Slot s, int generation) {
        s.player.createMessage((type, payload) -> s.input.onRendererSeek(generation)).send();
    }

    private void seekActive(Slot s, long pos) {
        int generation = s.input.beginSeek(pos);
        output.bumpGeneration();
        s.player.seekTo(pos);
        markRendererSeek(s, generation);
        syncSlotPeriodMapping(s, true);
        retargetSpareOnSeek(pos);
        s.loading.beginSeek(SystemClock.elapsedRealtime(), s.transferMeter.getTotalMediaBytes(), !wantPlay);
        emitLoadingTelemetry(s, true);
    }

    private void seek(float fraction, boolean resume) {
        main.post(() -> {
            Slot s = active;
            if (s == null || s.player == null || s.player.getDuration() <= 0) {
                if (s != null && s.input != null) s.input.clearPendingSeek();
                if (resume) send(s, "OnResumeSeekFailed", "duration");
                return;
            }
            long pos = (long) (s.player.getDuration() * (double) fraction);
            if (!s.descriptor.seekable || !s.player.isCurrentMediaItemSeekable()) {
                if (!resume && (fraction <= 0.03f || pos <= 1500L)) {
                    restartUnseekableFromStart(s);
                } else {
                    if (s.input != null) s.input.clearPendingSeek();
                    if (resume) send(s, "OnResumeSeekFailed", "unseekable");
                }
                return;
            }
            s.initialSeekMs = 0L;
            s.endedSent = false;
            clearNativeCueText(s);
            if (resume) s.resumeMs = pos;
            seekActive(s, pos);
        });
    }
    public void SeekToPosition(float f) { seek(f, false); }
    public void SeekToPositionForResume(float f) { seek(f, true); }
    public void SeekToPositionMs(long targetMs) {
        main.post(() -> {
            Slot s = active;
            if (s == null || s.player == null) return;
            long dur = s.player.getDuration();
            long pos = Math.max(0L, targetMs);
            if (dur > 0) pos = Math.min(pos, Math.max(0L, dur - 250L));
            if (!s.descriptor.seekable || !s.player.isCurrentMediaItemSeekable()) {
                if (pos <= 1500L) {
                    restartUnseekableFromStart(s);
                } else if (s.input != null) {
                    s.input.clearPendingSeek();
                }
                return;
            }
            s.initialSeekMs = 0L;
            s.endedSent = false;
            clearNativeCueText(s);
            seekActive(s, pos);
        });
    }
    public void startSendingProgress() { main.post(() -> sendProgress = true); }
    public void stopSendingProgress() { main.post(() -> sendProgress = false); }
    public void startSendingTimeUpdate() { main.post(() -> sendTime = true); }
    public void stopSendingTimeUpdate() { main.post(() -> sendTime = false); }
    public void ReportVideoHighestResolution() { main.post(() -> reportSize(active)); }
    private void bitrate(boolean highest) {
        main.post(() -> {
            if (active != null && active.player != null) active.player.setTrackSelectionParameters(active.player.getTrackSelectionParameters()
                .buildUpon().setForceHighestSupportedBitrate(highest).setForceLowestBitrate(!highest).build());
        });
    }
    public void SetBitrateToHighest() { bitrate(true); }
    public void SetBitrateToLowest() { bitrate(false); }
    @Override public void picoSurfaceState(int layerId, int state) {
        main.post(() -> {
            if (!disposed && (output.requestedPicoSurface(false) == layerId ||
                    output.requestedPicoSurface(true) == layerId))
                UnityPlayer.UnitySendMessage(receiver, "OnPicoVideoSurface", layerId + "," + state);
        });
    }
    @Override public void colorInfoChanged(VideoOutput.Input input, int transferCode, int colorSpace, int dataSpace,
                                           int dv5InputMode, int sourceTransfer, int codecTransfer) {
        main.post(() -> {
            if (disposed || active == null || active.input != input) return;
            String payload = transferCode + "," + colorSpace + "," + Integer.toHexString(dataSpace)
                + "," + dv5InputMode + "," + sourceTransfer + "," + codecTransfer;
            send(active, "OnPicoVideoColorInfo", payload);
        });
    }
    @Override public void candidateColorInfoChanged(VideoOutput.Input input, int transferCode, int colorSpace, int dataSpace,
                                                    int dv5InputMode, int sourceTransfer, int codecTransfer) {
        main.post(() -> {
            if (disposed || spare == null || spare.input != input) return;
            String payload = transferCode + "," + colorSpace + "," + Integer.toHexString(dataSpace)
                + "," + dv5InputMode + "," + sourceTransfer + "," + codecTransfer;
            send(spare, "OnPicoCandidateColorInfo", payload);
        });
    }
    public int GetPicoHdrHardwareCaps() {
        return disposed ? 0 : output.getHdrHardwareCapsSync();
    }
    public boolean IsPicoSpaceProHardware() {
        return !disposed && output.isPicoSpaceProHardware();
    }
    public String GetActiveTrackId() {
        Slot s = active;
        return (!disposed && s != null && s.input != null) ? s.input.track : "";
    }
    /** 0 = inactive/cancelled, 1 = GL already switched (awaiting main-thread commit), 2 = main thread already committed. */
    public int QueryTrackSwitchState(String candidateTrack) {
        if (disposed || candidateTrack == null || candidateTrack.isEmpty()) return 0;
        Slot a = active;
        if (a != null && a.input != null && candidateTrack.equals(a.input.track)) return 2;
        if (candidateTrack.equals(output.glActiveTrackId())) return 1;
        return 0;
    }
    public void SetPicoNativeHdrDecoderAllowed(boolean allowed) {
        SpatialAudioProcessor.Renderers.picoPreferNativeHdr = allowed;
    }
    public void SetPicoDv5StaticRestoreAllowed(boolean allowed) {
        SpatialAudioProcessor.Renderers.picoDv5StaticRestoreAllowed = allowed;
        if (!disposed) output.setPicoDv5StaticRestoreAllowed(allowed);
    }
    public void SetPicoSdrColorCalibration(boolean enabled) {
        if (!disposed) output.setPicoSdrColorCalibration(enabled);
    }
    public static void onNativeImportFailed(int id) {
        synchronized (PlayerAPI.class) {
            Lease lease = leases.get(id);
            if (lease != null && lease.formatCode == VideoOutput.SURFACE_FMT_RGBA16F
                    && lease.owner != null && !lease.owner.disposed) {
                final PlayerAPI owner = lease.owner;
                lease.importFailed = true;
                lease.onImportFailed = () -> {
                    if (!owner.disposed) owner.output.onFp16AhbImportFailed();
                };
            }
        }
    }
    public void NotifyPicoFp16AhbImportFailed() {
        if (!disposed) output.onFp16AhbImportFailed();
    }
    ImageReader createHdrImageReader(int width, int height, int maxImages, int formatCode, int dataSpace) {
        if (android.os.Build.VERSION.SDK_INT < 33) return null;
        if (formatCode != VideoOutput.SURFACE_FMT_RGBA16F && formatCode != VideoOutput.SURFACE_FMT_RGBA8) return null;
        int hbFmt = formatCode == VideoOutput.SURFACE_FMT_RGBA16F
            ? HardwareBuffer.RGBA_FP16
            : HardwareBuffer.RGBA_8888;
        long usage = HardwareBuffer.USAGE_GPU_SAMPLED_IMAGE | HardwareBuffer.USAGE_GPU_COLOR_OUTPUT;
        if (!HardwareBuffer.isSupported(width, height, hbFmt, 1, usage)) return null;
        ImageReader.Builder builder = new ImageReader.Builder(width, height)
            .setMaxImages(Math.max(3, maxImages))
            .setUsage(usage)
            .setDefaultHardwareBufferFormat(hbFmt);
        if (dataSpace != 0) builder.setDefaultDataSpace(dataSpace);
        return builder.build();
    }
    public void BindPicoSurface(Surface s, boolean spherical, int version, int layerId, int width, int height) {
        BindPicoSurface(s, spherical, version, layerId, width, height, VideoOutput.SURFACE_FMT_RGBA8, VideoOutput.HDR_OUT_SDR);
    }
    public void BindPicoSurface(Surface s, boolean spherical, int version, int layerId, int width, int height,
                                int surfaceFormat, int hdrOutputTransfer) {
        if (disposed || layerId <= 0) return;
        output.reservePicoSurface(layerId, spherical);
        main.post(() -> {
            if (disposed || output.requestedPicoSurface(spherical) != layerId) return;
            if (spherical) {
                routeVersion = version;
                pano = true;
                if (active != null) active.firstPano = false;
                output.setOnDevice3D(false, true, 0f, NativeDepthPipeline.DEFAULT_CONVERGENCE);
            } else if (active != null) active.firstFlat = false;
            output.bind(s, spherical, layerId, width, height, surfaceFormat, hdrOutputTransfer);
            if (spherical) output.modes(true, flat, layerId);
        });
    }
    public boolean RetirePicoSurface(int layerId, boolean spherical) {
        return output.retirePicoSurface(layerId, spherical);
    }
    public void ClearPicoPanoSurface() {
        output.retirePicoSurface(output.requestedPicoSurface(true), true);
    }
    private volatile Boolean picoEmulator;
    public boolean IsPicoEmulator() {
        if (picoEmulator == null) picoEmulator = detectPicoEmulator();
        return picoEmulator;
    }
    private static boolean detectPicoEmulator() {
        // Native translation may advertise ARM to this process. Goldfish codecs still
        // identify the emulator, where an external video Surface can kill the runtime.
        String hardware = android.os.Build.HARDWARE;
        if ("pico_spaceos_emulator_x86_64".equals(android.os.Build.DEVICE)
                || "swan_x86_64".equals(android.os.Build.MODEL)
                || hardware.contains("ranchu") || hardware.contains("goldfish")
                || android.os.Build.PRODUCT.contains("sdk_gphone")
                || System.getProperty("os.arch", "").contains("x86")) return true;
        for (String abi : android.os.Build.SUPPORTED_ABIS) if (abi.startsWith("x86")) return true;
        for (android.media.MediaCodecInfo codec :
                new android.media.MediaCodecList(android.media.MediaCodecList.ALL_CODECS).getCodecInfos())
            if (codec.getName().startsWith("c2.goldfish.")) return true;
        return false;
    }
    public void RoutePicoPanorama(int version) {
        if (!picoPlayer || disposed || version == 0) return;
        main.post(() -> {
            if (disposed) return;
            routeVersion = version;
            pano = true;
            if (active != null) active.firstPano = false;
            output.setOnDevice3D(false, true, 0f, NativeDepthPipeline.DEFAULT_CONVERGENCE);
            output.routePicoPanorama(version);
        });
    }
    public void EnablePicoMeshOutput() {
        main.post(() -> {
            if (active != null) active.firstUnityRgb = false;
            output.enablePicoMeshOutput();
        });
    }
    public void SetFlatOVRSurface(Surface s) {
        main.post(() -> { if (active != null) active.firstFlat = false; output.bind(s, false); });
    }
    public void ClearFlatOVRSurface() {
        if (picoPlayer) output.retirePicoSurface(output.requestedPicoSurface(false), false);
        else output.unbindSync(false);
    }
    public void RoutePano(Surface s, int version) {
        main.post(() -> {
            routeVersion = version; pano = true; if (active != null) active.firstPano = false;
            output.setOnDevice3D(false, true, 0f, NativeDepthPipeline.DEFAULT_CONVERGENCE);
            output.bind(s, true); output.modes(true, flat);
        });
    }
    public void ExitPano(int version) {
        int oldPano = output.requestedPicoSurface(true);
        main.post(() -> {
            routeVersion = version; pano = false; flat = true;
            if (active != null) { active.firstFlat = false; active.firstUnityRgb = false; }
            output.modes(false, true);
            if (picoPlayer) output.retirePicoSurface(oldPano, true);
            else output.bind(null, true);
            Slot owner = active;
            output.gl.post(() -> main.post(() -> { if (!pano && routeVersion == version) send(owner, "OnPanoModeDisabled", Integer.toString(version)); }));
        });
    }
    public void EnableFlatOverlayMode() { main.post(() -> { flat = true; if (active != null) active.firstFlat = false; output.modes(pano, true); }); }
    public void DisableFlatOverlayMode() { main.post(() -> { flat = false; output.modes(pano, false); }); }
    public void SetUnityRgbOutput(boolean enabled, boolean highRes, int maxWidth, int maxHeight) {
        main.post(() -> {
            if (active != null) active.firstUnityRgb = false;
            output.setUnityRgbOutput(enabled, highRes, maxWidth, maxHeight);
        });
    }
    public void SetOnDevice3DEnabled(boolean enabled, boolean immediateExit, float strength, float convergence) {
        main.post(() -> {
            if (!disposed) output.setOnDevice3D(enabled, immediateExit, strength, convergence);
        });
    }
    public void SetOnDevice3DParams(float strength, float convergence) {
        if (!disposed) output.setOnDevice3DParams(strength, convergence);
    }
    public void SetOnDevice3DSharpness(int level) {
        main.post(() -> {
            if (!disposed) output.setOnDevice3DSharpness(level);
        });
    }
    public void SetPicoMono2StereoEnabled(boolean enabled) {
        main.post(() -> {
            if (!disposed) output.setPicoMono2StereoEnabled(enabled);
        });
    }
    public void SetPicoMono2StereoExtreme(boolean enabled) {
        main.post(() -> {
            if (!disposed) output.setPicoMono2StereoExtreme(enabled);
        });
    }
    public void SetOnDevice3DAdvancedParams(
        float strength,
        float convergence,
        float depthContrast,
        float adaptiveContrast,
        boolean depthFilter,
        boolean smoothing,
        boolean edgeBlend
    ) {
        main.post(() -> {
            if (!disposed) output.setOnDevice3DAdvancedParams(
                strength, convergence, depthContrast, adaptiveContrast,
                depthFilter, smoothing, edgeBlend);
        });
    }
    public void SetVideoEnhanceConfig(int srMode, float srStrength) {
        main.post(() -> {
            if (!disposed) output.setVideoEnhanceConfig(srMode, srStrength);
        });
    }
    public void SetVideoEnhanceConfig(int srMode, float srStrength, int animeTier, int vfiMode) {
        main.post(() -> {
            if (!disposed) output.setVideoEnhanceConfig(srMode, srStrength, animeTier, vfiMode);
        });
    }
    public int GetRenderedEnhancement() { return output.renderedEnhancement; }
    public String GetPicoAudioBadge() {
        Slot s = active;
        Format f = s == null ? null : s.playingAudio;
        if (f == null) return "";
        if ("audio/eac3".equals(f.sampleMimeType) || "audio/eac3-joc".equals(f.sampleMimeType)) return "DD+";
        if ("audio/ac3".equals(f.sampleMimeType)) return "DD";
        if ("audio/true-hd".equals(f.sampleMimeType)) return "TrueHD";
        if ("audio/flac".equals(f.sampleMimeType)) return f.sampleRate > 48000 ? "Hi-Res" : "FLAC";
        if ("audio/alac".equals(f.sampleMimeType)) return "ALAC";
        if (f.channelCount == 8) return "7.1";
        if (f.channelCount == 6) return "5.1";
        return "";
    }
    public String GetVideoEnhanceStatus() {
        return output.getVideoEnhanceStatusSync();
    }
    public void RefreshDisplayTiming() {
        output.refreshDisplayTimingAsync();
    }
    public void RefreshDisplayTiming(float openXrHz) {
        output.refreshDisplayTimingAsync(openXrHz);
    }
    public int GetThermalStatus() {
        if (Build.VERSION.SDK_INT >= 29) {
            try {
                PowerManager pm = (PowerManager) context.getSystemService(Context.POWER_SERVICE);
                if (pm != null) return pm.getCurrentThermalStatus();
            } catch (RuntimeException ignored) {}
        }
        return 0;
    }
    public void NotifyOnDevice3DDiscontinuity() {
        main.post(() -> {
            if (active != null && active.input != null) {
                active.input.markDiscontinuity();
            }
            output.notifyOnDevice3DDiscontinuity();
        });
    }
    public String GetOnDevice3DStatus() {
        return output.getOnDevice3DStatusSync();
    }
    public boolean IsPicoMono2StereoSupported() {
        return !IsPicoEmulator() && PicoMono2StereoPipeline.isSupportedOnDevice(context);
    }
    public byte[] InferMono2StereoPhoto(byte[] rgbaBytes, int width, int height, float strength) {
        if (IsPicoEmulator()) return null;
        return PicoMono2StereoPipeline.inferPhotoSbs(context, rgbaBytes, width, height, strength);
    }
    public void SetFlatCornerUV(float v) { output.geometry(v, 0); }
    public void SetFlatFeatherWidth(float v) { output.geometry(v, 1); }
    public void SetFlatHorizontalDisparityAdjustment(float v) { output.geometry(v, 2); }
    public void SetFlatImmersive(float v) { output.geometry(v, 3); }
    public void SetFlatSliderValue(float v) { output.geometry(v, 4); }
    public void SetFlatBlur(float v) { output.geometry(v, 5); }
    public void SetProjection(int mode) { output.geometry(mode, 6); }
    public void SetStereoLayout(String track, int layout) {
        main.post(() -> {
            if (active == null || !active.input.track.equals(track) || layout == active.input.layout) return;
            if (layout != 0) output.setOnDevice3D(false, true, 0f, NativeDepthPipeline.DEFAULT_CONVERGENCE);
            active.input.layout = layout;
            if (active.player != null) reportSize(active);
            output.modes(pano, flat);
        });
    }
    public void SetFlatScreenAspectRatio(float v) { output.geometry(v, 7); }
    public void SetNativeEyeFlatten(float v) { output.geometry(v, 8); }
    public void SetFlatRelightBlend(float v) { output.geometry(v, 9); }
    public void SetFlatOutwardPad(float v) { output.geometry(v, 10); }
    public void SetFlatRoomTransmission(float v) { output.geometry(v, 11); }
    public void SetPicoFlatFlipY(boolean enabled) {
        if (picoPlayer && !disposed) output.setPicoFlatFlipY(enabled);
    }
    public void SetPicoSceneVideo(boolean enabled) {
        if (!picoPlayer || disposed) return;
        main.post(() -> {
            if (disposed) return;
            // Re-arm the first-frame event for the destination, including
            // returns from immersive playback with a paused decoder.
            if (active != null) {
                active.firstUnityRgb = false;
                if (!enabled) active.firstFlat = false;
            }
            output.setPicoSceneVideo(enabled);
        });
    }
    public void SetFlatPresentation(float aspect, float corner, float feather, float outwardPad,
                                    float immersive, float slider, float relightBlend, float nativeEyeFlatten) {
        output.flatPresentation(aspect, corner, feather, outwardPad, immersive, slider, relightBlend, nativeEyeFlatten);
    }
    public void SetFlatMonoHalfAllowed(boolean allowed, int stereoAckEpoch) {
        output.setFlatMonoHalfAllowed(allowed, stereoAckEpoch);
    }
    public void SetPanoDisparity(float disparity) { output.setPanoDisparity(disparity); }
    public void SetPanoZoom(float zoom) { output.setPanoZoom(zoom); }
    public void SetPanoVerticalOffset(float offset) {
        main.post(() -> {
            if (!disposed) output.setPanoVerticalOffset(offset);
        });
    }
    public void SetChromaKeyConfig(int mode, float tolerance, float smoothness, float spillSuppression) {
        main.post(() -> {
            if (disposed) return;
            int safeMode = (mode >= 0 && mode <= 3) ? mode : 0;
            int epoch = ++chromaConfigEpoch;
            latestChromaMode = safeMode;
            if (safeMode != 0) latestRvmEnabled = false;
            output.setChromaKeyConfig(safeMode, tolerance, smoothness, spillSuppression, epoch);
        });
    }
    public void SetRvmMattingConfig(boolean enabled, boolean immediateExit, float threshold, float edgeSoftness, float foregroundBoost,
                                    boolean vr180PopOut, String modelUrl, String modelSha256, int epoch) {
        main.post(() -> {
            if (disposed) return;
            rvmConfigEpoch = epoch;
            latestRvmEnabled = enabled;
            if (enabled) latestChromaMode = 0;
            output.setRvmMattingConfig(enabled, immediateExit, threshold, edgeSoftness, foregroundBoost, vr180PopOut, modelUrl, modelSha256, epoch);
        });
    }
    public void SetRvmMattingParams(float threshold, float edgeSoftness, float foregroundBoost, boolean vr180PopOut) {
        main.post(() -> {
            if (!disposed) output.setRvmMattingParams(threshold, edgeSoftness, foregroundBoost, vr180PopOut);
        });
    }
    public String GetRvmMattingStatus() {
        return output.getRvmMattingStatusSync();
    }
    public void SetStereoEyeSwap(boolean swapped) {
        main.post(() -> {
            if (!disposed) output.setStereoEyeSwap(swapped);
        });
    }
    public void SetPictureSaturation(float saturation) { output.setPictureSaturation(saturation); }
    public void SetPictureSharpen(int value) { output.setPictureSharpen(value); }
}
