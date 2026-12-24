using System;
using System.Collections;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    public sealed class SpatialClient
    {
#if ABPLAYER_PICO
        internal const string OutputProfile = "pico_space_pro";
        private const string ProfileQuery = "?output_profile=" + OutputProfile;
        private const string ProfileSuffix = "&output_profile=" + OutputProfile;
#else
        internal const string OutputProfile = "quest";
        private const string ProfileQuery = "";
        private const string ProfileSuffix = "";
#endif
        internal const string ItemsPath = "/api/spatial/items" + ProfileQuery;
        readonly NetworkManager network;
        readonly CatalogTransport http;
        internal SpatialClient(NetworkManager network, CatalogTransport http) { this.network = network; this.http = http; }

        public IEnumerator Get(string path, Action<JObject, long> done) => http.Request(false, path, done);

        public static string NormalizeQualityPreset(string qualityPreset, string fallback = "quality")
        {
            string p = (qualityPreset ?? "").Trim().ToLowerInvariant();
            if (p == "fast") return "fast";
            if (p == "quality") return "quality";
            return fallback;
        }

        internal static string UnwrapCoverUrl(string cover)
        {
            if (string.IsNullOrEmpty(cover)) return "";
            const string marker = "/api/spatial/proxy/image?";
            int idx = cover.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return cover;
            int u = cover.IndexOf("url=", idx + marker.Length, StringComparison.OrdinalIgnoreCase);
            if (u < 0) return cover;
            string rest = cover.Substring(u + 4);
            int amp = rest.IndexOf('&');
            if (amp >= 0) rest = rest.Substring(0, amp);
            try { string decoded = Uri.UnescapeDataString(rest); return string.IsNullOrEmpty(decoded) ? cover : decoded; }
            catch { return cover; }
        }

        public Func<Action<JObject, long>, IEnumerator> Queue(
            CatalogMedia media,
            bool focus = false,
            string uriOverride = null,
            string qualityPreset = "quality") => callback =>
        {
            string uri = string.IsNullOrEmpty(uriOverride) ? media.Uri : uriOverride;
            string preset = NormalizeQualityPreset(qualityPreset, "quality");
            var body = new JObject
            {
                ["uri"] = uri,
                ["source"] = media.Source,
                ["title"] = media.Title,
                ["creator"] = media.Author,
                ["cover_url"] = UnwrapCoverUrl(media.Cover),
                ["duration_seconds"] = media.Duration,
                ["is_native_3d"] = media.Native,
                ["stereo_mode"] = media.Layout == "tb" ? "ou" : "sbs",
                ["quality_preset"] = preset
            };
#if ABPLAYER_PICO
            body["output_profile"] = OutputProfile;
#endif
            if (focus) body["focus"] = true;
            if (!string.IsNullOrEmpty(media.LibraryId)) body["library_id"] = media.LibraryId;
            return http.Request(false, "/api/spatial/jobs", callback, "POST", body);
        };

        public IEnumerator Focus(SpatialCacheItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.Id) || string.IsNullOrWhiteSpace(network.spatialOrigin)) yield break;
            yield return http.Request(false, ItemPath(item) + "/focus", (_, __) => { }, "POST", new JObject());
        }

        public static string ItemPath(SpatialCacheItem item) => "/api/spatial/items/" + CatalogTransport.Q(item.Id);

        public string Stream2DUrl(string source, string uri) => string.IsNullOrWhiteSpace(uri) ? "" :
            CatalogTransport.Url(network.spatialOrigin, "/api/spatial/stream2d?source=" +
                CatalogTransport.Q(source) + "&uri=" + CatalogTransport.Q(uri) + ProfileSuffix);

        public Func<Action<JObject, long>, IEnumerator> TaskAction(SpatialCacheItem item, string action) =>
            callback => action == "delete" ? http.Request(false, ItemPath(item), callback, "DELETE") :
                action == "cancel" ? CancelWithFallback(item, callback) :
                throw new ArgumentException("不支持的任务操作", nameof(action));

        IEnumerator CancelWithFallback(SpatialCacheItem item, Action<JObject, long> callback)
        {
            JObject res = null; long code = 0;
            yield return http.Request(false, ItemPath(item) + "/cancel", (j, c) => { res = j; code = c; }, "POST", new JObject());
            if (res == null && (code == 404 || code == 405))
                yield return http.Request(false, ItemPath(item), (j, c) => { res = j; code = c; }, "DELETE");
            callback(res, code);
        }

        public Func<Action<JObject, long>, IEnumerator> Clear() =>
            callback => http.Request(false, "/api/spatial/cache/clear-unretained" + ProfileQuery, callback, "POST", new JObject());

        public IEnumerator ResolveSubtitles(string uri, string[] preferredLanguages, Action<JObject, long> done)
        {
            var body = new JObject { ["uri"] = uri ?? "" };
            if (preferredLanguages != null && preferredLanguages.Length > 0)
                body["preferred_languages"] = new JArray(preferredLanguages);
            return http.Request(false, "/api/spatial/subtitles/resolve", done, "POST", body);
        }

        public IEnumerator GetSubtitleTrack(string jsonPathOrUrl, Action<JObject, long> done)
        {
            string path = jsonPathOrUrl ?? "";
            if (Uri.TryCreate(path, UriKind.Absolute, out var abs)) path = abs.PathAndQuery;
            return http.Request(false, path, done);
        }

        public IEnumerator StartSubtitleTranscription(string uri, string[] preferredLanguages, string language, Action<JObject, long> done)
        {
            var body = new JObject { ["uri"] = uri ?? "" };
            if (preferredLanguages != null && preferredLanguages.Length > 0)
                body["preferred_languages"] = new JArray(preferredLanguages);
            if (!string.IsNullOrEmpty(language))
                body["language"] = language;
            return http.Request(false, "/api/spatial/subtitles/transcriptions", done, "POST", body);
        }

        public IEnumerator GetSubtitleTranscription(string jobId, Action<JObject, long> done) =>
            http.Request(false, "/api/spatial/subtitles/transcriptions/" + CatalogTransport.Q(jobId ?? ""), done);

        public IEnumerator CancelSubtitleTranscription(string jobId, Action<JObject, long> done) =>
            http.Request(false, "/api/spatial/subtitles/transcriptions/" + CatalogTransport.Q(jobId ?? ""), done, "DELETE");

        public IEnumerator TranslateSubtitleTrack(string trackId, string targetLanguage, Action<JObject, long> done) =>
            http.Request(false, "/api/spatial/subtitles/tracks/" + CatalogTransport.Q(trackId ?? "") + "/translations",
                done, "POST", new JObject { ["target_language"] = targetLanguage ?? "zh-Hans" });

        // Decoupling Hook #3: Target resolution and FPS are supplied dynamically by the headset client.
        public IEnumerator StartEnhanceSession(
            string uri,
            string srMode,
            string vfiMode,
            int targetHeight,
            float targetFps,
            double startSec,
            Action<JObject, long> done)
        {
            var body = new JObject
            {
                ["uri"] = uri ?? "",
                ["sr_mode"] = string.IsNullOrEmpty(srMode) ? "off" : srMode,
                ["vfi_mode"] = string.IsNullOrEmpty(vfiMode) ? "off" : vfiMode,
                ["start_sec"] = Math.Max(0d, startSec),
                ["segment_seconds"] = 0.5
            };
            if (targetHeight > 0) body["target_height"] = targetHeight;
            if (targetFps > 0f) body["target_fps"] = Math.Round(targetFps, 2);
            return http.Request(false, "/api/spatial/enhance/sessions", done, "POST", body);
        }

        public IEnumerator SeekEnhanceSession(string sessionId, double positionSec, Action<JObject, long> done) =>
            http.Request(false, "/api/spatial/enhance/sessions/" + CatalogTransport.Q(sessionId ?? "") + "/seek",
                done, "POST", new JObject { ["position_sec"] = Math.Max(0d, positionSec) });

        public IEnumerator DeleteEnhanceSession(string sessionId, Action<JObject, long> done = null) =>
            http.Request(false, "/api/spatial/enhance/sessions/" + CatalogTransport.Q(sessionId ?? ""),
                done ?? ((_, __) => { }), "DELETE");

        public string EnhanceStreamUrl(string relativePath) => string.IsNullOrWhiteSpace(relativePath)
            ? ""
            : CatalogTransport.Url(network.spatialOrigin, relativePath);
    }
}
