package com.abplayer.xr;

import java.util.ArrayList;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import okhttp3.HttpUrl;

// Stream sniffer + URL/UA/Bilibili recognition helper (pure Java, offline-testable).
final class WebSniffer {
    private static final int LIMIT = 24;
    private static final Pattern SEGMENT = Pattern.compile(
        "(?:^|[-_.])(?:init(?:ialization)?|seg(?:ment)?|frag(?:ment)?|chunk|part)[-_.]?[0-9]*(?:[._-]|$)");
    private static final Pattern NUMBERED_CHUNK = Pattern.compile(
        "\\.(?:[pf]?\\d+\\.)?\\d{1,5}\\.(?:mp4|m4v|webm|flv)$");
    private static final Pattern AD_HOST_PREFIX = Pattern.compile(
        "^(?:ad|ads|adv|adserver|adservice|advideo|adcdn|adsmind|vlivead|pgdt)\\.");
    private static final Pattern AD_PATH_SEGMENT = Pattern.compile(
        "^(?:ad|ads|adv|advert|advideo|adsmind|preroll|midroll|postroll|commercial|sponsor|vast|gdt)$");
    private static final Pattern AD_FILE_TOKEN = Pattern.compile(
        "(?:^|[-_.])(?:preroll|midroll|postroll|advert|advideo|adsmind)(?:[-_.]|$)");
    private static final String[] AD_HOST_SUFFIXES = {
        "gdt.qq.com", "ugdtimg.com", "gdtimg.com", "e.qq.com", "l.qq.com", "omgmta.qq.com",
        "pgdt.gtimg.cn", "pgdt.gtimg.com", "ad.video.qq.com", "ads.video.qq.com",
        "cupid.iqiyi.com", "afp.iqiyi.com", "atm.youku.com", "da.mgtv.com",
        "doubleclick.net", "googlesyndication.com", "googleadservices.com", "2mdn.net",
        "tanx.com", "alimama.com", "pos.baidu.com", "cpro.baidu.com", "eclick.baidu.com",
        "pangolin-sdk-toutiao.com", "pglstatp-toutiao.com", "ad.toutiao.com", "ad.oceanengine.com",
        "miaozhen.com", "admaster.com.cn"
    };
    private static final Pattern SCHEME = Pattern.compile("^[a-zA-Z][a-zA-Z0-9+.-]*:");
    private static final Pattern BARE_BV = Pattern.compile("^(BV1[A-Za-z0-9]{9})(?:[?&]p=(\\d+))?$");
    private static final Pattern BV_IN_PATH = Pattern.compile("(?:^|/)(BV1[A-Za-z0-9]{9})(?:$|/|\\?)");
    private static final Pattern BV_EXACT = Pattern.compile("^(BV1[A-Za-z0-9]{9})$");
    private static final Pattern PGC_IN_PATH = Pattern.compile("/bangumi/play/(ep\\d+|ss\\d+)(?:$|/|\\?)", Pattern.CASE_INSENSITIVE);
    private static final Pattern AV_IN_PATH = Pattern.compile("/video/(av\\d+)(?:$|/|\\?)", Pattern.CASE_INSENSITIVE);
    private static final Pattern BILI_DESKTOP_PAGE = Pattern.compile(
        "/(?:(?:video/(?:BV1[a-z0-9]{9}|av[0-9]+)|bangumi/play/(?:ep|ss)[0-9]+)/?)?", Pattern.CASE_INSENSITIVE);
    private static final Pattern CHROME_VER = Pattern.compile("Chrome/([0-9]+(?:\\.[0-9]+)*)");
    private static final Pattern BILI_TITLE_SUFFIX = Pattern.compile(
        "(?:\\s*[-_—–|]\\s*(?:哔哩哔哩[_\\-\\s]*bilibili|哔哩哔哩|bilibili))+$", Pattern.CASE_INSENSITIVE);

    private final LinkedHashMap<String, Video> videos = new LinkedHashMap<>();
    private int nextId;

    static final class Video {
        final int id;
        final String url, type, mime, host, name;
        final Map<String, String> headers = new LinkedHashMap<>();

        Video(int id, String url, HttpUrl parsed, String type) {
            this.id = id;
            this.url = url;
            this.type = type;
            mime = type.equals("HLS") ? "application/x-mpegURL" : type.equals("DASH") ? "application/dash+xml" : "";
            host = parsed.host();
            List<String> segments = parsed.pathSegments();
            name = segments.get(segments.size() - 1);
        }
    }

    static final class BiliTarget {
        final String id;
        final String url;
        final int page;

        BiliTarget(String id, String url, int page) {
            this.id = id;
            this.url = url;
            this.page = page;
        }
    }

    static HttpUrl http(String raw) {
        if (raw == null || raw.length() > 8192 || raw.indexOf('\\') >= 0 ||
                !(raw.regionMatches(true, 0, "https://", 0, 8) || raw.regionMatches(true, 0, "http://", 0, 7))) return null;
        HttpUrl u = HttpUrl.parse(raw);
        return u != null && u.username().isEmpty() && u.password().isEmpty() ? u : null;
    }

    static String address(String raw) {
        String s = raw == null ? "" : raw.trim();
        if (s.isEmpty() || s.length() > 8192 || s.indexOf('\\') >= 0) return "";
        Matcher bareBv = BARE_BV.matcher(s);
        if (bareBv.matches()) {
            String bvid = bareBv.group(1);
            int p = parsePositiveInt(bareBv.group(2));
            return "https://www.bilibili.com/video/" + bvid + (p > 1 ? "?p=" + p : "");
        }
        if (!s.contains("://") && !s.matches("^[^/\\s]+:\\d+(/.*)?$")) {
            if (SCHEME.matcher(s).find()) return "";
            if (s.contains(" ") || (!s.contains(".") && !s.equals("localhost")))
                return HttpUrl.get("https://www.bing.com/search").newBuilder().addQueryParameter("q", s).build().toString();
        }
        HttpUrl u = http(s.contains("://") ? s : "https://" + s);
        return u == null ? "" : desktopPage(u).toString();
    }

    static HttpUrl desktopPage(HttpUrl u) {
        // Only these mobile pages have the same path on the desktop site.
        if (!u.host().equals("m.bilibili.com") || u.port() != HttpUrl.defaultPort(u.scheme()) ||
                !BILI_DESKTOP_PAGE.matcher(u.encodedPath()).matches()) return u;
        return u.newBuilder().host("www.bilibili.com").build();
    }

    static BiliTarget bilibiliTarget(String rawUrl) {
        HttpUrl u = http(rawUrl);
        if (u == null) return null;
        String host = u.host().toLowerCase(Locale.ROOT);
        if (!host.equals("bilibili.com") && !host.endsWith(".bilibili.com")) return null;

        String path = u.encodedPath();
        int page = parsePositiveInt(u.queryParameter("p"));
        if (page <= 0) page = 1;

        Matcher bvPath = BV_IN_PATH.matcher(path);
        if (bvPath.find()) {
            String bvid = bvPath.group(1);
            return new BiliTarget(bvid, canonicalBvUrl(bvid, page), page);
        }
        String queryBv = u.queryParameter("bvid");
        if (queryBv != null) {
            Matcher bvQuery = BV_EXACT.matcher(queryBv.trim());
            if (bvQuery.matches()) {
                String bvid = bvQuery.group(1);
                return new BiliTarget(bvid, canonicalBvUrl(bvid, page), page);
            }
        }
        Matcher pgc = PGC_IN_PATH.matcher(path);
        if (pgc.find()) {
            String id = pgc.group(1).toLowerCase(Locale.ROOT);
            return new BiliTarget(id, "https://www.bilibili.com/bangumi/play/" + id, 1);
        }
        Matcher av = AV_IN_PATH.matcher(path);
        if (av.find()) {
            String id = av.group(1).toLowerCase(Locale.ROOT);
            return new BiliTarget(id, "https://www.bilibili.com/video/" + id + (page > 1 ? "?p=" + page : ""), page);
        }
        return null;
    }

    static String cleanBilibiliTitle(String rawTitle, String fallbackId) {
        String s = rawTitle == null ? "" : rawTitle.trim();
        if (!s.isEmpty()) {
            s = BILI_TITLE_SUFFIX.matcher(s).replaceFirst("").trim();
        }
        return s.isEmpty() ? (fallbackId == null ? "" : fallbackId) : s;
    }

    static String desktopUserAgent(String defaultUa) {
        String chromeVersion = "131.0.0.0";
        if (defaultUa != null && !defaultUa.isEmpty()) {
            Matcher m = CHROME_VER.matcher(defaultUa);
            if (m.find()) chromeVersion = m.group(1);
        }
        return "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/" + chromeVersion + " Safari/537.36";
    }

    private static String canonicalBvUrl(String bvid, int page) {
        return "https://www.bilibili.com/video/" + bvid + (page > 1 ? "?p=" + page : "");
    }

    private static int parsePositiveInt(String raw) {
        if (raw == null || raw.isEmpty()) return 0;
        try {
            int val = Integer.parseInt(raw.trim());
            return val > 0 ? val : 0;
        } catch (NumberFormatException ignored) {
            return 0;
        }
    }

    static boolean sameOrigin(HttpUrl a, HttpUrl b) {
        return a != null && b != null && a.scheme().equals(b.scheme()) && a.host().equals(b.host()) && a.port() == b.port();
    }

    static boolean isLikelyAdOrChunk(HttpUrl url, boolean isManifest) {
        if (url == null) return true;
        String host = url.host().toLowerCase(Locale.ROOT);
        if (AD_HOST_PREFIX.matcher(host).find()) return true;
        for (String suffix : AD_HOST_SUFFIXES) {
            if (host.equals(suffix) || host.endsWith("." + suffix)) return true;
        }
        for (String seg : url.pathSegments()) {
            String low = seg.toLowerCase(Locale.ROOT);
            if (AD_PATH_SEGMENT.matcher(low).matches()) return true;
        }
        String file = url.pathSegments().get(url.pathSize() - 1).toLowerCase(Locale.ROOT);
        if (AD_FILE_TOKEN.matcher(file).find()) return true;
        for (int i = 0; i < url.querySize(); i++) {
            String qk = url.queryParameterName(i).toLowerCase(Locale.ROOT);
            if (qk.equals("adid") || qk.equals("ad_id") || qk.equals("adtype") || qk.equals("ad_type")
                    || qk.equals("posid") || qk.equals("ad_pos") || qk.equals("orderid")) {
                return true;
            }
            if (qk.equals("oid") && (host.endsWith(".qq.com") || host.endsWith(".gtimg.cn") || host.endsWith(".gtimg.com"))) {
                return true;
            }
            if (!isManifest && (qk.equals("range") || qk.equals("bytestart"))) {
                return true;
            }
        }
        if (!isManifest && NUMBERED_CHUNK.matcher(file).find()) return true;
        return false;
    }

    static String type(HttpUrl url, String contentType, boolean videoElement) {
        String file = url.pathSegments().get(url.pathSize() - 1).toLowerCase(Locale.ROOT);
        int dot = file.lastIndexOf('.');
        String ext = dot >= 0 ? file.substring(dot + 1) : "";
        if (ext.equals("ts") || ext.equals("m4s") || ext.equals("aac") || ext.equals("key")) return "";
        String mime = contentType == null ? "" : contentType.toLowerCase(Locale.ROOT);
        String fmt = url.queryParameter("format");
        String qType = url.queryParameter("type");
        String lowFmt = fmt == null ? "" : fmt.toLowerCase(Locale.ROOT);
        String lowType = qType == null ? "" : qType.toLowerCase(Locale.ROOT);
        boolean isHls = ext.equals("m3u8") || mime.contains("mpegurl") || lowFmt.equals("m3u8") || lowType.equals("hls");
        boolean isDash = ext.equals("mpd") || mime.contains("dash+xml") || lowFmt.equals("mpd") || lowType.equals("dash");
        if (isHls || isDash) {
            return isLikelyAdOrChunk(url, true) ? "" : (isHls ? "HLS" : "DASH");
        }
        if (SEGMENT.matcher(file).find() || isLikelyAdOrChunk(url, false)) return "";
        switch (ext) {
            case "mp4": case "m4v": case "webm": case "mov": case "mkv": case "flv": case "avi": case "3gp":
                return ext.toUpperCase(Locale.ROOT);
            default:
                return videoElement || mime.startsWith("video/") ? "视频" : "";
        }
    }

    void clear() { videos.clear(); }

    boolean observe(String raw, String mime, boolean fromVideo, Map<String, String> headers) {
        HttpUrl url = http(raw);
        if (url == null) return false;
        String type = type(url, mime, fromVideo);
        if (type.isEmpty()) return false;
        String key = url.newBuilder().fragment(null).build().toString();
        Video v = videos.get(key);
        boolean fresh = v == null;
        if (fresh) {
            v = new Video(++nextId, key, url, type);
            if (videos.size() >= LIMIT) {
                Video last = ranked().get(LIMIT - 1);
                if (v.mime.isEmpty() || !last.mime.isEmpty()) return false;
                videos.remove(last.url);
            }
            videos.put(key, v);
        }
        for (Map.Entry<String, String> entry : headers.entrySet()) {
            String h = entry.getKey(), value = entry.getValue();
            if (value == null || value.length() > 2048 || value.indexOf('\r') >= 0 || value.indexOf('\n') >= 0) continue;
            if ("User-Agent".equalsIgnoreCase(h)) v.headers.put("User-Agent", value);
            if ("Referer".equalsIgnoreCase(h) || "Origin".equalsIgnoreCase(h)) {
                HttpUrl ref = http(value);
                if (ref == null) continue;
                String origin = ref.newBuilder().encodedPath("/").query(null).fragment(null).build().toString();
                if ("Origin".equalsIgnoreCase(h)) v.headers.put("Origin", origin.substring(0, origin.length() - 1));
                else v.headers.put("Referer", ref.newBuilder().query(null).fragment(null).build().toString());
            }
        }
        return fresh;
    }

    List<Video> ranked() {
        List<Video> rows = new ArrayList<>(videos.values());
        Collections.sort(rows, (a, b) -> Boolean.compare(a.mime.isEmpty(), b.mime.isEmpty()));
        return rows;
    }

    Video find(int id) {
        for (Video v : videos.values()) if (v.id == id) return v;
        return null;
    }
}
