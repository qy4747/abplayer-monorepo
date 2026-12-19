package com.abplayer.xr;

import android.content.ClipData;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.os.Parcelable;
import java.io.ByteArrayOutputStream;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/**
 * Parses Horizon OS / Android external playback Intents for both the MX Player contract
 * (ACTION_VIEW + data URI + headers + title + position + subs/subs.name/subs.enable + ClipData)
 * and the PiliPlus / abplayer://play dual-track contract (extras or query params with
 * single-layer URL decoding). Also owns strict header sanitization and origin-scoping helpers
 * shared with PlayerAPI.
 */
public final class ExternalLaunchParser {
    private ExternalLaunchParser() {}

    public static final class SubtitleItem {
        public String uri = "";
        public String label = "";
        public String language = "";
        public String mimeType = "";
        public final Map<String, String> headers = new LinkedHashMap<>();

        public SubtitleItem() {}

        public SubtitleItem(String uri, String label, String language, String mimeType) {
            this.uri = uri == null ? "" : uri.trim();
            this.label = label == null ? "" : label.trim();
            this.language = language == null ? "" : language.trim();
            this.mimeType = mimeType == null ? "" : mimeType.trim();
        }
    }

    public static final class ParsedRequest {
        public int deliveryId;
        public String action = "";
        public String videoUrl = "";
        public String audioUrl = "";
        public String title = "";
        public String mimeType = "";
        public boolean seekable = true;
        public long startPositionMs = 0L;
        public boolean hasExplicitAudioHeaders = false;
        public final Map<String, String> headers = new LinkedHashMap<>();
        public final Map<String, String> audioHeaders = new LinkedHashMap<>();
        public final List<SubtitleItem> subtitles = new ArrayList<>();

        public String toJson() {
            try {
                JSONObject root = new JSONObject();
                root.put("deliveryId", deliveryId);
                root.put("action", action == null ? "" : action);
                root.put("videoUrl", videoUrl == null ? "" : videoUrl);
                root.put("audioUrl", audioUrl == null ? "" : audioUrl);
                root.put("title", title == null ? "" : title);
                root.put("mimeType", mimeType == null ? "" : mimeType);
                root.put("seekable", seekable);
                root.put("startPositionMs", Math.max(0L, startPositionMs));
                root.put("hasExplicitAudioHeaders", hasExplicitAudioHeaders);
                root.put("headers", mapToJsonObject(headers));
                root.put("audioHeaders", mapToJsonObject(audioHeaders));
                JSONArray subsArr = new JSONArray();
                for (int i = 0; i < subtitles.size(); i++) {
                    SubtitleItem sub = subtitles.get(i);
                    if (sub == null || sub.uri == null || sub.uri.isEmpty()) continue;
                    JSONObject subObj = new JSONObject();
                    subObj.put("uri", sub.uri);
                    subObj.put("label", sub.label == null ? "" : sub.label);
                    subObj.put("language", sub.language == null ? "" : sub.language);
                    subObj.put("mimeType", sub.mimeType == null ? "" : sub.mimeType);
                    subObj.put("headers", mapToJsonObject(sub.headers));
                    subsArr.put(subObj);
                }
                root.put("subtitles", subsArr);
                return root.toString();
            } catch (JSONException e) {
                return "{}";
            }
        }
    }

    public static boolean isForbiddenHeader(String name) {
        if (name == null) return true;
        String trimmed = name.trim();
        if (trimmed.isEmpty()) return true;
        String lower = trimmed.toLowerCase(Locale.ROOT);
        if ("host".equals(lower)
                || "range".equals(lower)
                || "accept-encoding".equals(lower)
                || "content-length".equals(lower)
                || "transfer-encoding".equals(lower)
                || "connection".equals(lower)) return true;
        for (int i = 0; i < trimmed.length(); i++) {
            char c = trimmed.charAt(i);
            if (c <= 0x20 || c >= 0x7f || c == ':') return true;
        }
        return false;
    }

    public static boolean isSensitiveAuthHeader(String name) {
        if (name == null) return false;
        String lower = name.trim().toLowerCase(Locale.ROOT);
        return "authorization".equals(lower)
            || "cookie".equals(lower)
            || "proxy-authorization".equals(lower)
            || "x-access-token".equals(lower)
            || "x-emby-token".equals(lower)
            || "x-mediabrowser-token".equals(lower);
    }

    public static boolean isSafeCrossOriginMediaHeader(String name) {
        if (name == null) return false;
        String lower = name.trim().toLowerCase(Locale.ROOT);
        return "user-agent".equals(lower)
            || "referer".equals(lower)
            || "origin".equals(lower)
            || "accept".equals(lower)
            || "accept-language".equals(lower);
    }

    public static boolean containsSensitiveAuthHeader(Map<String, String> headers) {
        if (headers == null || headers.isEmpty()) return false;
        for (String name : headers.keySet()) {
            if (isSensitiveAuthHeader(name)) return true;
        }
        return false;
    }

    public static Map<String, String> sanitizeHeaders(Map<String, String> raw) {
        Map<String, String> result = new LinkedHashMap<>();
        if (raw == null || raw.isEmpty()) return result;
        Map<String, String> canonicalByLower = new LinkedHashMap<>();
        for (Map.Entry<String, String> entry : raw.entrySet()) {
            if (entry.getKey() == null || entry.getValue() == null) continue;
            String key = entry.getKey().trim();
            if (isForbiddenHeader(key)) continue;
            String value = stripControlChars(entry.getValue());
            String lower = key.toLowerCase(Locale.ROOT);
            String previousKey = canonicalByLower.put(lower, key);
            if (previousKey != null && !previousKey.equals(key)) {
                result.remove(previousKey);
            }
            result.put(key, value);
        }
        return result;
    }

    public static Map<String, String> parseAlternatingHeaders(String[] raw) {
        Map<String, String> map = new LinkedHashMap<>();
        if (raw == null || raw.length == 0) return map;
        String first = raw[0] == null ? "" : raw[0].trim();
        if (first.indexOf(':') > 0) {
            for (String line : raw) {
                if (line == null) continue;
                int colon = line.indexOf(':');
                if (colon > 0) {
                    map.put(line.substring(0, colon).trim(), line.substring(colon + 1).trim());
                }
            }
            return sanitizeHeaders(map);
        }
        for (int i = 0; i + 1 < raw.length; i += 2) {
            String k = raw[i];
            String v = raw[i + 1];
            if (k != null && v != null) {
                map.put(k.trim(), v);
            }
        }
        return sanitizeHeaders(map);
    }

    public static String extractOrigin(String rawUrl) {
        if (rawUrl == null) return "";
        String trimmed = rawUrl.trim();
        if (trimmed.isEmpty()) return "";
        try {
            URI uri = URI.create(trimmed);
            String scheme = uri.getScheme();
            if (scheme == null) return "";
            String lowerScheme = scheme.toLowerCase(Locale.ROOT);
            if (!"http".equals(lowerScheme) && !"https".equals(lowerScheme)) return "";
            String host = uri.getHost();
            if (host == null || host.isEmpty()) {
                // Fallback for hostnames containing underscores that java.net.URI leaves in authority
                String authority = uri.getRawAuthority();
                if (authority == null || authority.isEmpty()) return "";
                int at = authority.lastIndexOf('@');
                String hostPort = at >= 0 ? authority.substring(at + 1) : authority;
                int port = defaultPort(lowerScheme);
                if (hostPort.startsWith("[")) {
                    int end = hostPort.indexOf(']');
                    if (end <= 0) return "";
                    host = hostPort.substring(0, end + 1);
                    if (end + 1 < hostPort.length() && hostPort.charAt(end + 1) == ':') {
                        port = parsePort(hostPort.substring(end + 2), port);
                    }
                } else {
                    int colon = hostPort.lastIndexOf(':');
                    if (colon > 0) {
                        host = hostPort.substring(0, colon);
                        port = parsePort(hostPort.substring(colon + 1), port);
                    } else {
                        host = hostPort;
                    }
                }
                if (host.isEmpty()) return "";
                return lowerScheme + "://" + host.toLowerCase(Locale.ROOT) + ":" + port;
            }
            int port = uri.getPort();
            if (port <= 0) port = defaultPort(lowerScheme);
            return lowerScheme + "://" + host.toLowerCase(Locale.ROOT) + ":" + port;
        } catch (IllegalArgumentException e) {
            return "";
        }
    }

    public static boolean isSameOrigin(String originOrUrlA, String urlB) {
        String a = extractOrigin(originOrUrlA);
        String b = extractOrigin(urlB);
        return !a.isEmpty() && a.equals(b);
    }

    /**
     * Evaluates whether a single sanitized header may be attached to an HTTP hop targeting targetUrl.
     * - Host and Range are always forbidden (managed by Media3).
     * - Sensitive auth headers (Authorization, Cookie, Proxy-Authorization, X-Access-Token)
     *   are strictly restricted to the allowed origin (scheme + host + port) on every redirect hop.
     * - When strictOrigin is true, non-standard custom headers are also restricted to allowedOrigin.
     */
    public static boolean isHeaderAllowedForTarget(
            String headerName, boolean strictOrigin, String allowedOrigin, String targetUrl) {
        if (isForbiddenHeader(headerName)) return false;
        if (isSensitiveAuthHeader(headerName)) {
            return isSameOrigin(allowedOrigin, targetUrl);
        }
        if (strictOrigin && !isSafeCrossOriginMediaHeader(headerName)) {
            return isSameOrigin(allowedOrigin, targetUrl);
        }
        return true;
    }

    /**
     * Decodes percent-encoded UTF-8 sequences (%XX) strictly ONE layer, preserving '+' literally
     * so signed URLs / base64 tokens never get corrupted or double-decoded.
     */
    public static String decodePercentOnce(String input) {
        if (input == null || input.isEmpty()) return "";
        if (input.indexOf('%') < 0) return input;
        ByteArrayOutputStream out = new ByteArrayOutputStream(input.length());
        int len = input.length();
        for (int i = 0; i < len; i++) {
            char c = input.charAt(i);
            if (c == '%' && i + 2 < len) {
                int hi = hexDigit(input.charAt(i + 1));
                int lo = hexDigit(input.charAt(i + 2));
                if (hi >= 0 && lo >= 0) {
                    out.write((hi << 4) | lo);
                    i += 2;
                    continue;
                }
            }
            if (c < 0x80) {
                out.write(c);
            } else {
                byte[] utf8 = String.valueOf(c).getBytes(StandardCharsets.UTF_8);
                out.write(utf8, 0, utf8.length);
            }
        }
        return new String(out.toByteArray(), StandardCharsets.UTF_8);
    }

    public static Map<String, String> parseRawQueryOnce(String rawQuery) {
        Map<String, String> params = new LinkedHashMap<>();
        if (rawQuery == null || rawQuery.isEmpty()) return params;
        int start = 0;
        int len = rawQuery.length();
        while (start <= len) {
            int amp = rawQuery.indexOf('&', start);
            String pair = amp < 0 ? rawQuery.substring(start) : rawQuery.substring(start, amp);
            if (!pair.isEmpty()) {
                int eq = pair.indexOf('=');
                String rawKey = eq < 0 ? pair : pair.substring(0, eq);
                String rawVal = eq < 0 ? "" : pair.substring(eq + 1);
                String key = decodePercentOnce(rawKey).trim().toLowerCase(Locale.ROOT);
                String val = decodePercentOnce(rawVal);
                if (!key.isEmpty()) {
                    params.put(key, val);
                }
            }
            if (amp < 0) break;
            start = amp + 1;
        }
        return params;
    }

    public static Map<String, String> parseHeadersJson(String json) {
        Map<String, String> map = new LinkedHashMap<>();
        if (json == null) return map;
        String s = json.trim();
        if (s.length() < 2 || s.charAt(0) != '{') return map;
        try {
            return parseHeadersFromJsonObject(new JSONObject(s));
        } catch (JSONException ignored) {
            return map;
        }
    }

    private static Map<String, String> parseHeadersFromJsonObject(JSONObject obj) {
        Map<String, String> map = new LinkedHashMap<>();
        if (obj == null) return map;
        for (Iterator<String> it = obj.keys(); it.hasNext(); ) {
            String key = it.next();
            if (key == null) continue;
            Object val = obj.opt(key);
            if (val == null || val == JSONObject.NULL || val instanceof JSONObject || val instanceof JSONArray) {
                continue;
            }
            map.put(key, String.valueOf(val));
        }
        return sanitizeHeaders(map);
    }

    public static List<SubtitleItem> parseSubtitlesJsonOrUri(String raw) {
        List<SubtitleItem> list = new ArrayList<>();
        if (raw == null) return list;
        String s = raw.trim();
        if (s.isEmpty()) return list;
        if (s.startsWith("[")) {
            try {
                JSONArray arr = new JSONArray(s);
                for (int i = 0; i < arr.length(); i++) {
                    Object elem = arr.opt(i);
                    if (elem instanceof String) {
                        String uri = ((String) elem).trim();
                        if (!uri.isEmpty()) {
                            list.add(new SubtitleItem(uri, "", "", inferSubtitleMimeType(uri)));
                        }
                    } else if (elem instanceof JSONObject) {
                        SubtitleItem item = subtitleFromJsonObject((JSONObject) elem);
                        if (item != null && !item.uri.isEmpty()) list.add(item);
                    }
                }
            } catch (JSONException ignored) { }
            return list;
        }
        if (s.startsWith("{")) {
            try {
                SubtitleItem item = subtitleFromJsonObject(new JSONObject(s));
                if (item != null && !item.uri.isEmpty()) list.add(item);
            } catch (JSONException ignored) { }
            return list;
        }
        list.add(new SubtitleItem(s, "", "", inferSubtitleMimeType(s)));
        return list;
    }

    private static SubtitleItem subtitleFromJsonObject(JSONObject obj) {
        if (obj == null) return null;
        SubtitleItem item = new SubtitleItem();
        for (Iterator<String> it = obj.keys(); it.hasNext(); ) {
            String key = it.next();
            if (key == null) continue;
            Object val = obj.opt(key);
            if (val == null || val == JSONObject.NULL) continue;
            if ("headers".equalsIgnoreCase(key) && val instanceof JSONObject) {
                item.headers.putAll(parseHeadersFromJsonObject((JSONObject) val));
            } else if (!(val instanceof JSONObject) && !(val instanceof JSONArray)) {
                String text = String.valueOf(val).trim();
                if ("uri".equalsIgnoreCase(key) || "url".equalsIgnoreCase(key)) item.uri = text;
                else if ("label".equalsIgnoreCase(key) || "name".equalsIgnoreCase(key)) item.label = text;
                else if ("language".equalsIgnoreCase(key) || "lang".equalsIgnoreCase(key)) item.language = text;
                else if ("mimeType".equalsIgnoreCase(key) || "mime".equalsIgnoreCase(key)) item.mimeType = text;
            }
        }
        if (item.mimeType.isEmpty() && !item.uri.isEmpty()) {
            item.mimeType = inferSubtitleMimeType(item.uri);
        }
        return item;
    }

    public static String inferSubtitleMimeType(String uri) {
        if (uri == null || uri.isEmpty()) return "";
        String lower = uri.toLowerCase(Locale.ROOT);
        int q = lower.indexOf('?');
        if (q >= 0) lower = lower.substring(0, q);
        int hash = lower.indexOf('#');
        if (hash >= 0) lower = lower.substring(0, hash);
        if (lower.endsWith(".srt")) return "application/x-subrip";
        if (lower.endsWith(".vtt") || lower.endsWith(".webvtt")) return "text/vtt";
        if (lower.endsWith(".ass") || lower.endsWith(".ssa")) return "text/x-ssa";
        if (lower.endsWith(".ttml") || lower.endsWith(".xml") || lower.endsWith(".dfxp")) return "application/ttml+xml";
        return "";
    }

    public static boolean isLikelySubtitleUri(String uri) {
        return !inferSubtitleMimeType(uri).isEmpty();
    }

    public static boolean isDeepLinkPlayUri(String rawUri) {
        if (rawUri == null) return false;
        String lower = rawUri.trim().toLowerCase(Locale.ROOT);
        return lower.startsWith("abplayer://play")
            && (lower.length() == "abplayer://play".length()
                || lower.charAt("abplayer://play".length()) == '?'
                || lower.charAt("abplayer://play".length()) == '/'
                || lower.charAt("abplayer://play".length()) == '#');
    }

    /**
     * Parses an Android Intent received in AbPlayerActivity.onCreate / onNewIntent.
     * Explicit Intent extras consistently override deep-link query parameters when both are present.
     * Returns null for normal launcher intents or history re-launches.
     */
    public static ParsedRequest parseIntent(Intent intent, int deliveryId) {
        if (intent == null) return null;
        if ((intent.getFlags() & Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY) != 0) return null;

        String action = intent.getAction() == null ? "" : intent.getAction();
        Uri data = intent.getData();
        String dataStr = data == null ? "" : data.toString();
        Map<String, Object> lowerExtras = buildLowerExtras(intent.getExtras());

        boolean hasExplicitVideo = !getStringExtra(lowerExtras, "video_url").isEmpty()
            || !getStringExtra(lowerExtras, "url").isEmpty();
        if (Intent.ACTION_MAIN.equals(action) && dataStr.isEmpty() && !hasExplicitVideo) {
            return null;
        }

        boolean isDeepLink = isDeepLinkPlayUri(dataStr);
        boolean isBrowserEntry = isDeepLink || intent.hasCategory(Intent.CATEGORY_BROWSABLE);
        Map<String, String> queryParams = Collections.emptyMap();
        if (isDeepLink) {
            String trimmed = dataStr.trim();
            int hash = trimmed.indexOf('#');
            String noFrag = hash >= 0 ? trimmed.substring(0, hash) : trimmed;
            int q = noFrag.indexOf('?');
            if (q >= 0) {
                queryParams = parseRawQueryOnce(noFrag.substring(q + 1));
            }
        }

        List<String> clipUris = new ArrayList<>();
        ClipData clip = intent.getClipData();
        if (clip != null) {
            for (int i = 0; i < clip.getItemCount(); i++) {
                ClipData.Item item = clip.getItemAt(i);
                if (item != null && item.getUri() != null) {
                    clipUris.add(item.getUri().toString());
                }
            }
        }

        String videoUrl = firstNonEmpty(
            getStringExtra(lowerExtras, "video_url"),
            getStringExtra(lowerExtras, "url"),
            sanitizeDeepLinkUrl(queryParams.get("video_url")),
            sanitizeDeepLinkUrl(queryParams.get("url")),
            isDeepLink ? "" : dataStr
        );
        if (videoUrl.isEmpty() && !clipUris.isEmpty()) {
            videoUrl = trimOrEmpty(clipUris.get(0));
        }
        if (videoUrl.isEmpty()) return null;

        String audioUrl = firstNonEmpty(
            getStringExtra(lowerExtras, "audio_url"),
            getStringExtra(lowerExtras, "audiourl"),
            sanitizeDeepLinkUrl(queryParams.get("audio_url"))
        );
        String title = firstNonEmpty(
            getStringExtra(lowerExtras, "title"),
            getStringExtra(lowerExtras, "extra_title"),
            queryParams.get("title"),
            queryParams.get("extra_title")
        );
        String resolvedMime = firstNonEmpty(
            getStringExtra(lowerExtras, "mime_type"),
            getStringExtra(lowerExtras, "mimetype"),
            queryParams.get("mime_type"),
            intent.getType()
        );

        boolean seekable = true;
        String qSeekable = queryParams.get("seekable");
        if (qSeekable != null) {
            seekable = parseBooleanFlag(qSeekable, true);
        }
        if (lowerExtras.containsKey("seekable")) {
            seekable = parseBooleanFlag(lowerExtras.get("seekable"), seekable);
        }

        long startPositionMs = 0L;
        String qPos = firstNonEmpty(
            queryParams.get("position"),
            queryParams.get("start_ms"),
            queryParams.get("start_position_ms"),
            queryParams.get("startpositionms")
        );
        if (!qPos.isEmpty()) {
            startPositionMs = parseStartPositionMs(qPos, 0L);
        }
        Object extraPos = firstPresent(lowerExtras, "position", "start_ms", "start_position_ms", "startpositionms");
        if (extraPos != null) {
            long parsedExtraPos = parseStartPositionMs(extraPos, -1L);
            if (parsedExtraPos >= 0L) {
                startPositionMs = parsedExtraPos;
            }
        }

        // Layer 1: deep-link query headers (lowest precedence)
        Map<String, String> rawHeaders = new LinkedHashMap<>();
        String qRef = trimOrEmpty(queryParams.get("referer"));
        if (!qRef.isEmpty()) putHeaderCaseInsensitive(rawHeaders, "Referer", qRef);
        String qUa = firstNonEmpty(queryParams.get("ua"), queryParams.get("user_agent"), queryParams.get("user-agent"));
        if (!qUa.isEmpty()) putHeaderCaseInsensitive(rawHeaders, "User-Agent", qUa);
        String qHeaders = queryParams.get("headers");
        if (qHeaders != null && !qHeaders.trim().isEmpty()) {
            putAllHeadersCaseInsensitive(rawHeaders, parseHeadersJson(qHeaders));
        }

        // Layer 2: explicit Intent extras (always override query params regardless of header casing)
        String eRef = firstNonEmpty(
            getStringExtra(lowerExtras, "referer"),
            getStringExtra(lowerExtras, "http_referer")
        );
        if (!eRef.isEmpty()) putHeaderCaseInsensitive(rawHeaders, "Referer", eRef);
        String eUa = firstNonEmpty(
            getStringExtra(lowerExtras, "ua"),
            getStringExtra(lowerExtras, "user_agent"),
            getStringExtra(lowerExtras, "user-agent")
        );
        if (!eUa.isEmpty()) putHeaderCaseInsensitive(rawHeaders, "User-Agent", eUa);
        Object extraHeadersObj = lowerExtras.get("headers");
        if (extraHeadersObj != null) {
            putAllHeadersCaseInsensitive(rawHeaders, extractHeadersObject(extraHeadersObj));
        }
        Map<String, String> sanitizedHeaders = sanitizeHeaders(rawHeaders);

        // Explicit audio headers (query < explicit extras)
        Map<String, String> rawAudioHeaders = new LinkedHashMap<>();
        String qAudioHeaders = queryParams.get("audio_headers");
        if (qAudioHeaders != null && !qAudioHeaders.trim().isEmpty()) {
            putAllHeadersCaseInsensitive(rawAudioHeaders, parseHeadersJson(qAudioHeaders));
        }
        Object extraAudioHeadersObj = firstPresent(lowerExtras, "audio_headers", "audioheaders");
        if (extraAudioHeadersObj != null) {
            putAllHeadersCaseInsensitive(rawAudioHeaders, extractHeadersObject(extraAudioHeadersObj));
        }
        Map<String, String> sanitizedExplicitAudio = sanitizeHeaders(rawAudioHeaders);
        boolean hasExplicitAudioHeaders = !sanitizedExplicitAudio.isEmpty();

        Map<String, String> finalAudioHeaders = new LinkedHashMap<>();
        if (!audioUrl.isEmpty()) {
            if (hasExplicitAudioHeaders) {
                finalAudioHeaders.putAll(sanitizedExplicitAudio);
            } else {
                String videoOrigin = extractOrigin(videoUrl);
                boolean sameOriginAudio = !videoOrigin.isEmpty() && isSameOrigin(videoOrigin, audioUrl);
                for (Map.Entry<String, String> entry : sanitizedHeaders.entrySet()) {
                    if (sameOriginAudio || isSafeCrossOriginMediaHeader(entry.getKey())) {
                        finalAudioHeaders.put(entry.getKey(), entry.getValue());
                    }
                }
            }
        }

        ParsedRequest req = new ParsedRequest();
        req.deliveryId = deliveryId;
        req.action = action;
        req.videoUrl = videoUrl;
        req.audioUrl = audioUrl;
        req.title = title;
        req.mimeType = resolvedMime;
        req.seekable = seekable;
        req.startPositionMs = Math.max(0L, startPositionMs);
        req.hasExplicitAudioHeaders = !audioUrl.isEmpty() && hasExplicitAudioHeaders;
        req.headers.putAll(sanitizedHeaders);
        if (!req.audioUrl.isEmpty()) {
            req.audioHeaders.putAll(finalAudioHeaders);
        }

        Set<String> seenSubs = new LinkedHashSet<>();
        List<String> subNames = extractStringList(firstPresent(lowerExtras, "subs.name", "subs.names"));
        Object rawExtraSubs = lowerExtras.get("subs");
        if (rawExtraSubs instanceof String) {
            List<SubtitleItem> parsed = parseSubtitlesJsonOrUri((String) rawExtraSubs);
            for (int i = 0; i < parsed.size(); i++) {
                SubtitleItem sub = parsed.get(i);
                if (sub == null || sub.uri.isEmpty() || !seenSubs.add(sub.uri)) continue;
                if (sub.label.isEmpty() && i < subNames.size()) sub.label = trimOrEmpty(subNames.get(i));
                req.subtitles.add(sub);
            }
        } else if (rawExtraSubs != null) {
            List<String> subUris = extractStringList(rawExtraSubs);
            for (int i = 0; i < subUris.size(); i++) {
                String subUri = trimOrEmpty(subUris.get(i));
                if (subUri.isEmpty() || !seenSubs.add(subUri)) continue;
                String subName = i < subNames.size() ? trimOrEmpty(subNames.get(i)) : "";
                req.subtitles.add(new SubtitleItem(subUri, subName, "", inferSubtitleMimeType(subUri)));
            }
        }

        String qSubs = queryParams.get("subs");
        if (qSubs != null && !qSubs.trim().isEmpty()) {
            for (SubtitleItem sub : parseSubtitlesJsonOrUri(qSubs)) {
                if (sub == null) continue;
                String safeSubUri = sanitizeDeepLinkUrl(sub.uri);
                if (!safeSubUri.isEmpty() && seenSubs.add(safeSubUri)) {
                    sub.uri = safeSubUri;
                    req.subtitles.add(sub);
                }
            }
        }

        for (int i = 0; i < clipUris.size(); i++) {
            String clipUri = trimOrEmpty(clipUris.get(i));
            if (clipUri.isEmpty() || clipUri.equals(req.videoUrl) || clipUri.equals(req.audioUrl)) continue;
            if (isLikelySubtitleUri(clipUri) && seenSubs.add(clipUri)) {
                req.subtitles.add(new SubtitleItem(clipUri, "", "", inferSubtitleMimeType(clipUri)));
            }
        }

        applySubtitleEnablePreference(req.subtitles, lowerExtras.get("subs.enable"));

        // Unified post-merge URI boundary validation by entry type:
        // - Browser / DeepLink entries strictly allow http(s) across ALL merged fields (extras, query, data, ClipData, subs.enable).
        // - Local ACTION_VIEW entries allow http(s)/content/file while blocking app-private/system sandbox paths.
        if (!isAllowedLaunchUri(req.videoUrl, isBrowserEntry)) {
            return null;
        }
        if (!req.audioUrl.isEmpty() && !isAllowedLaunchUri(req.audioUrl, isBrowserEntry)) {
            req.audioUrl = "";
            req.audioHeaders.clear();
            req.hasExplicitAudioHeaders = false;
        }
        for (int i = req.subtitles.size() - 1; i >= 0; i--) {
            SubtitleItem sub = req.subtitles.get(i);
            if (sub == null || !isAllowedLaunchUri(sub.uri, isBrowserEntry)) {
                req.subtitles.remove(i);
            }
        }
        return req;
    }

    private static void applySubtitleEnablePreference(List<SubtitleItem> subtitles, Object rawEnable) {
        if (rawEnable == null || rawEnable instanceof Boolean) return;
        List<String> preferredUris = new ArrayList<>();
        if (rawEnable instanceof String) {
            String s = ((String) rawEnable).trim();
            if (s.isEmpty() || "true".equalsIgnoreCase(s) || "false".equalsIgnoreCase(s)
                    || "1".equals(s) || "0".equals(s)) {
                return;
            }
            for (SubtitleItem sub : parseSubtitlesJsonOrUri(s)) {
                if (sub != null && !sub.uri.isEmpty()) preferredUris.add(sub.uri);
            }
        } else {
            preferredUris.addAll(extractStringList(rawEnable));
        }
        if (preferredUris.isEmpty()) return;

        List<SubtitleItem> prioritized = new ArrayList<>(subtitles.size() + preferredUris.size());
        Set<String> promoted = new LinkedHashSet<>();
        for (int i = 0; i < preferredUris.size(); i++) {
            String target = trimOrEmpty(preferredUris.get(i));
            if (target.isEmpty() || !promoted.add(target)) continue;
            SubtitleItem found = null;
            for (int j = 0; j < subtitles.size(); j++) {
                SubtitleItem candidate = subtitles.get(j);
                if (candidate != null && target.equals(candidate.uri)) {
                    found = candidate;
                    break;
                }
            }
            if (found != null) {
                prioritized.add(found);
            } else {
                prioritized.add(new SubtitleItem(target, "", "", inferSubtitleMimeType(target)));
            }
        }
        for (int j = 0; j < subtitles.size(); j++) {
            SubtitleItem existing = subtitles.get(j);
            if (existing != null && !promoted.contains(existing.uri)) {
                prioritized.add(existing);
            }
        }
        subtitles.clear();
        subtitles.addAll(prioritized);
    }

    private static Map<String, Object> buildLowerExtras(Bundle extras) {
        Map<String, Object> map = new LinkedHashMap<>();
        if (extras == null) return map;
        Set<String> keys;
        try {
            keys = extras.keySet();
        } catch (RuntimeException e) {
            return map;
        }
        for (String key : keys) {
            if (key == null) continue;
            String lower = key.trim().toLowerCase(Locale.ROOT);
            if (lower.isEmpty()) continue;
            Object val;
            try {
                val = extras.get(key);
            } catch (RuntimeException e) {
                continue;
            }
            if (val == null) continue;
            if (!map.containsKey(lower) || key.equals(lower)) {
                map.put(lower, val);
            }
        }
        return map;
    }

    private static Object firstPresent(Map<String, Object> map, String... keys) {
        if (map == null || keys == null) return null;
        for (String key : keys) {
            if (map.containsKey(key)) return map.get(key);
        }
        return null;
    }

    private static String getStringExtra(Map<String, Object> lowerExtras, String lowerKey) {
        Object val = lowerExtras.get(lowerKey);
        if (val instanceof String) return ((String) val).trim();
        if (val instanceof CharSequence) return val.toString().trim();
        if (val instanceof Uri) return val.toString().trim();
        return "";
    }

    private static Map<String, String> extractHeadersObject(Object raw) {
        if (raw == null) return Collections.emptyMap();
        if (raw instanceof String[]) {
            return parseAlternatingHeaders((String[]) raw);
        }
        if (raw instanceof CharSequence[]) {
            CharSequence[] arr = (CharSequence[]) raw;
            String[] strings = new String[arr.length];
            for (int i = 0; i < arr.length; i++) {
                strings[i] = arr[i] == null ? null : arr[i].toString();
            }
            return parseAlternatingHeaders(strings);
        }
        if (raw instanceof String) {
            return parseHeadersJson((String) raw);
        }
        if (raw instanceof List<?>) {
            List<?> list = (List<?>) raw;
            List<String> strings = new ArrayList<>(list.size());
            for (int i = 0; i < list.size(); i++) {
                Object elem = list.get(i);
                if (elem != null) strings.add(String.valueOf(elem));
            }
            return parseAlternatingHeaders(strings.toArray(new String[0]));
        }
        if (raw instanceof Bundle) {
            Bundle bundle = (Bundle) raw;
            Map<String, String> map = new LinkedHashMap<>();
            try {
                for (String key : bundle.keySet()) {
                    if (key == null) continue;
                    try {
                        Object val = bundle.get(key);
                        if (val instanceof CharSequence || val instanceof Number || val instanceof Boolean) {
                            map.put(key, String.valueOf(val));
                        }
                    } catch (RuntimeException ignored) {
                        // Guard against malicious/unreadable custom Parcelable values in exported Intent Bundles.
                    }
                }
            } catch (RuntimeException ignored) {
                // Guard against BadParcelableException on bundle unparceling.
            }
            return sanitizeHeaders(map);
        }
        if (raw instanceof Map<?, ?>) {
            Map<?, ?> rawMap = (Map<?, ?>) raw;
            Map<String, String> map = new LinkedHashMap<>();
            for (Map.Entry<?, ?> entry : rawMap.entrySet()) {
                if (entry.getKey() == null || entry.getValue() == null) continue;
                map.put(String.valueOf(entry.getKey()), String.valueOf(entry.getValue()));
            }
            return sanitizeHeaders(map);
        }
        return Collections.emptyMap();
    }

    private static String sanitizeDeepLinkUrl(String raw) {
        String s = trimOrEmpty(raw);
        return isAllowedLaunchUri(s, true) ? s : "";
    }

    public static boolean isAllowedLaunchUri(String raw, boolean browserOrDeepLink) {
        String s = trimOrEmpty(raw);
        if (s.isEmpty()) return false;
        Uri parsed;
        try {
            parsed = Uri.parse(s);
        } catch (RuntimeException e) {
            return false;
        }
        String scheme = parsed.getScheme();
        if (scheme == null || scheme.isEmpty()) return false;
        String lowerScheme = scheme.toLowerCase(Locale.ROOT);
        if ("http".equals(lowerScheme) || "https".equals(lowerScheme)) {
            String host = parsed.getHost();
            if (host != null && !host.isEmpty()) return true;
            return !extractOrigin(s).isEmpty();
        }
        if (browserOrDeepLink) {
            // Browser / BROWSABLE / abplayer://play entries strictly forbid file://, content://, and other local schemes.
            return false;
        }
        if ("content".equals(lowerScheme)) {
            String authority = parsed.getAuthority();
            return authority != null && !authority.isEmpty();
        }
        if ("file".equals(lowerScheme)) {
            String path = parsed.getPath();
            return path != null && !path.isEmpty() && !isRestrictedLocalFilePath(path);
        }
        return false;
    }

    public static boolean isRestrictedLocalFilePath(String rawPath) {
        if (rawPath == null || rawPath.isEmpty()) return true;
        String norm = rawPath.replace('\\', '/').toLowerCase(Locale.ROOT);
        return norm.startsWith("/data/data/")
            || norm.startsWith("/data/user/")
            || norm.startsWith("/data/user_de/")
            || norm.startsWith("/proc/")
            || norm.equals("/proc")
            || norm.startsWith("/sys/")
            || norm.equals("/sys");
    }

    private static void putHeaderCaseInsensitive(Map<String, String> target, String key, String value) {
        if (target == null || key == null || value == null) return;
        String trimmedKey = key.trim();
        if (trimmedKey.isEmpty()) return;
        String existingMatch = null;
        for (String existing : target.keySet()) {
            if (existing != null && existing.equalsIgnoreCase(trimmedKey)) {
                existingMatch = existing;
                break;
            }
        }
        if (existingMatch != null) {
            target.remove(existingMatch);
        }
        target.put(trimmedKey, value);
    }

    private static void putAllHeadersCaseInsensitive(Map<String, String> target, Map<String, String> source) {
        if (target == null || source == null || source.isEmpty()) return;
        for (Map.Entry<String, String> entry : source.entrySet()) {
            putHeaderCaseInsensitive(target, entry.getKey(), entry.getValue());
        }
    }

    private static List<String> extractStringList(Object raw) {
        List<String> out = new ArrayList<>();
        if (raw == null) return out;
        if (raw instanceof Parcelable[]) {
            for (Parcelable p : (Parcelable[]) raw) {
                if (p instanceof Uri) {
                    String s = p.toString().trim();
                    if (!s.isEmpty()) out.add(s);
                }
            }
        } else if (raw instanceof String[]) {
            for (String s : (String[]) raw) {
                String trimmed = trimOrEmpty(s);
                if (!trimmed.isEmpty()) out.add(trimmed);
            }
        } else if (raw instanceof CharSequence[]) {
            for (CharSequence cs : (CharSequence[]) raw) {
                String trimmed = cs == null ? "" : cs.toString().trim();
                if (!trimmed.isEmpty()) out.add(trimmed);
            }
        } else if (raw instanceof List<?>) {
            for (Object elem : (List<?>) raw) {
                if (elem instanceof Uri) {
                    String s = elem.toString().trim();
                    if (!s.isEmpty()) out.add(s);
                } else if (elem instanceof CharSequence) {
                    String s = elem.toString().trim();
                    if (!s.isEmpty()) out.add(s);
                }
            }
        } else if (raw instanceof Uri) {
            String s = raw.toString().trim();
            if (!s.isEmpty()) out.add(s);
        } else if (raw instanceof CharSequence) {
            String s = raw.toString().trim();
            if (!s.isEmpty()) out.add(s);
        }
        return out;
    }

    private static boolean parseBooleanFlag(Object raw, boolean fallback) {
        if (raw instanceof Boolean) return (Boolean) raw;
        if (raw instanceof Number) return ((Number) raw).longValue() != 0L;
        if (raw instanceof CharSequence) {
            String low = raw.toString().trim().toLowerCase(Locale.ROOT);
            if ("false".equals(low) || "0".equals(low)) return false;
            if ("true".equals(low) || "1".equals(low)) return true;
        }
        return fallback;
    }

    private static long parseStartPositionMs(Object raw, long fallback) {
        if (raw instanceof Number) {
            long v = ((Number) raw).longValue();
            return v >= 0L ? v : 0L;
        }
        if (raw instanceof CharSequence) {
            String s = raw.toString().trim();
            if (s.isEmpty()) return fallback;
            try {
                long v = Long.parseLong(s);
                return v >= 0L ? v : 0L;
            } catch (NumberFormatException ignored) {
                try {
                    double d = Double.parseDouble(s);
                    if (Double.isFinite(d)) {
                        return d >= 0.0 ? Math.round(d) : 0L;
                    }
                } catch (NumberFormatException ignored2) { }
            }
        }
        return fallback;
    }

    private static JSONObject mapToJsonObject(Map<String, String> map) throws JSONException {
        JSONObject obj = new JSONObject();
        if (map != null) {
            for (Map.Entry<String, String> entry : map.entrySet()) {
                if (entry.getKey() != null && entry.getValue() != null) {
                    obj.put(entry.getKey(), entry.getValue());
                }
            }
        }
        return obj;
    }

    private static String trimOrEmpty(String s) {
        return s == null ? "" : s.trim();
    }

    private static String firstNonEmpty(String... values) {
        if (values == null) return "";
        for (String v : values) {
            if (v != null && !v.trim().isEmpty()) return v.trim();
        }
        return "";
    }

    private static int defaultPort(String scheme) {
        return "https".equals(scheme) ? 443 : 80;
    }

    private static int parsePort(String s, int fallback) {
        try {
            int p = Integer.parseInt(s);
            return (p > 0 && p <= 65535) ? p : fallback;
        } catch (NumberFormatException e) {
            return fallback;
        }
    }

    private static int hexDigit(char c) {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    }

    private static String stripControlChars(String value) {
        StringBuilder sb = new StringBuilder(value.length());
        for (int i = 0; i < value.length(); i++) {
            char c = value.charAt(i);
            if (c == '\r' || c == '\n' || c == 0) continue;
            sb.append(c);
        }
        return sb.toString();
    }
}
