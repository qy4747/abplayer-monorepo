using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    [Serializable]
    internal sealed class BilibiliCookieEntry
    {
        public string name = "";
        public string value = "";
        public string domain = ".bilibili.com";
        public string path = "/";
        public bool secure;
        public long expiresAtEpochSec;
    }

    public sealed class BilibiliQrStartResult
    {
        public bool Ok;
        public string QrCodeKey = "";
        public string Url = "";
        public string Error = "";
    }

    public sealed class BilibiliQrPollResult
    {
        public string Status = "waiting"; // waiting | scanned | confirmed | expired | failed | error
        public bool Verified;
        public bool LoggedIn;
        public long Mid;
        public string UserName = "";
        public string Message = "";
    }

    public sealed class BilibiliFavFolder
    {
        public long Id;
        public string Title = "";
        public string Cover = "";
        public int MediaCount;
    }

    public sealed class BilibiliUploaderCard
    {
        public long Mid;
        public string Name = "";
        public string Avatar = "";
        public int ArchiveCount = -1;
        public long Fans = -1;
    }

    /// <summary>
    /// Standalone on-device Bilibili client (100% direct HTTPS, zero PC server dependency).
    /// Split across partial files:
    /// - BilibiliClient.cs: Core constants, cookies/Keystore, HTTP/WBI helpers, visitor/nav dedup, URL &amp; 3D metadata helpers
    /// - BilibiliClient.Auth.cs: Session verify, QR login, logout, playback heartbeat
    /// - BilibiliClient.Feeds.cs: Recommend/short/popular/partition/search/dynamic/history/toview/favorites feeds
    /// - BilibiliClient.Playback.cs: UGC &amp; PGC view/season info, DASH/durl PlayURL, on-device Bilibili subtitles
    /// </summary>
    public sealed partial class BilibiliClient
    {
        public const string DefaultUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
            "AppleWebKit/537.36 (KHTML, like Gecko) " +
            "Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";

        const string DefaultApiOrigin = "https://api.bilibili.com";
        const string DefaultAppOrigin = "https://app.bilibili.com";
        const string DefaultSuggestOrigin = "https://s.search.bilibili.com";
        const string DefaultPassportOrigin = "https://passport.bilibili.com";
        const string DefaultReferer = "https://www.bilibili.com/";
        const string DefaultOriginHeader = "https://www.bilibili.com";
        const float WbiTtlSeconds = 1800f;
        const float ViewCacheTtlSeconds = 300f;
        const float PlayUrlCacheTtlSeconds = 180f;
        const float RegionRankCacheTtlSeconds = 300f;
        const float SuggestCacheTtlSeconds = 60f;
        const float SpiRetryCooldownSeconds = 5f;

        // Lightweight WebGL anti-risk-control parameters matching Bilibili web / PiliPlus WBI requests.
        const string DefaultDmImgList = "[]";
        const string DefaultDmImgInter = "{\"ds\":[],\"wh\":[0,0,0],\"of\":[0,0,0]}";
        const string DmAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 ,.-_/";
        static readonly System.Random DmRand = new();

        static readonly Regex BvRe = new(@"(BV1[A-Za-z0-9]{9})", RegexOptions.Compiled);
        static readonly Regex AvRe = new(@"\bav(\d{4,12})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex EpRe = new(@"(?:bangumi/play/|\b)ep(\d{1,12})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SsRe = new(@"(?:bangumi/play/|\b)ss(\d{1,12})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RedirectEpRe = new(@"/bangumi/play/ep(\d{1,12})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex UrlRe = new(@"(https?://[^\s\u3000""'<>【】\[\]（）()]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex PageQueryRe = new(@"(?:[?&]p=|\bp=)(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex BareB23Re = new(@"\b(b23\.tv/[A-Za-z0-9_-]+|bili2233\.cn/[A-Za-z0-9_-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex HtmlTagRe = new(@"<[^>]+>", RegexOptions.Compiled);

        static readonly string[] Ou3DKeywords =
        {
            "over-under", "over under",
            "top-bottom 3d", "top bottom 3d", "3d ou", "ou 3d", "tab 3d"
        };
        static readonly string[] Sbs3DKeywords =
        {
            "vr180", "vr 180", "vr_180", "vr-180", "3d sbs", "sbs 3d",
            "side by side", "side-by-side", "平行眼", "交叉眼", "vr3d", "3d vr", "vr 3d",
            "180° 3d", "180 3d"
        };
        static readonly string[] Vr180Keywords =
        {
            "vr180", "vr 180", "vr_180", "vr-180", "180 3d", "180° 3d", "180°3d", "180度3d", "180度 3d",
            "180vr", "180 vr", "180°vr", "180° vr", "180度vr", "180全景", "180°全景", "180度全景", "全景180", "halfequirect"
        };
        static readonly string[] Vr360Keywords =
        {
            "vr360", "vr 360", "vr_360", "vr-360", "360 vr", "360vr", "360° vr", "360°vr", "360度vr",
            "360 3d", "360° 3d", "360°3d", "360度3d", "360全景", "360°全景", "360度全景", "全景360", "equirectangular"
        };

        readonly NetworkManager network;
        readonly List<BilibiliCookieEntry> cookies = new();
        readonly List<BilibiliFavFolder> favoriteFolders = new();
        readonly Dictionary<string, (float fetchedAt, ViewInfo info)> viewCache = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, (float fetchedAt, JObject data)> dashCache = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<int, (float fetchedAt, List<JObject> rows)> regionRankCache = new();
        readonly Dictionary<string, (float fetchedAt, List<string> items)> suggestCache = new(StringComparer.OrdinalIgnoreCase);
        readonly List<long> recommendRecentAids = new();
        readonly string appSessionId = Guid.NewGuid().ToString("N").Substring(0, 8);
        string fallbackAppBuvid = "";
        int recommendFreshIdx;
        int regionFeedDisplayId;
        float appRecommendPausedUntil = -99999f;
        int appRecommendConsecutiveFailures;

        void ResetAppRecommendBackoff()
        {
            appRecommendPausedUntil = -99999f;
            appRecommendConsecutiveFailures = 0;
        }

        public void ClearRegionRankCache() => regionRankCache.Clear();

        string wbiImgKey = "";
        string wbiSubKey = "";
        float wbiFetchedAt = -99999f;
        float lastSpiFailureAt = -99999f;
        bool spiInFlight;
        bool navInFlight;
        JObject lastNavJson;
        long lastNavHttpCode;
        float lastNavFetchedAt = -99999f;
        int lastNavAuthVersion = -1;
        JObject lastNavResultJson;
        long lastNavResultHttpCode;
        int lastNavResultAuthVersion = -1;
        int favFoldersAuthVersion = -1;
        bool favFoldersLoaded;
        bool persistedCookieStoreUncertain;
        bool persistedClearPending;
        int authOpGeneration;
        int navVerifiedEpoch;
#if UNITY_ANDROID && !UNITY_EDITOR
        readonly HashSet<long> activeAndroidAuthReqIds = new();
#endif

        public void CancelPendingAuthRequests()
        {
            authOpGeneration++;
#if UNITY_ANDROID && !UNITY_EDITOR
            if (activeAndroidAuthReqIds.Count > 0)
            {
                var toCancel = new List<long>(activeAndroidAuthReqIds);
                activeAndroidAuthReqIds.Clear();
                for (int i = 0; i < toCancel.Count; i++)
                {
                    if (toCancel[i] > 0)
                    {
                        try { BridgeClass.CallStatic("cancelHttpGet", toCancel[i]); } catch { }
                    }
                }
            }
#endif
        }

        public bool LoggedIn { get; private set; }
        public bool HasAppAccessKey => LoggedIn && !string.IsNullOrEmpty(GetAppAccessKey());
        public bool IsVip { get; private set; }
        public long Mid { get; private set; }
        public string UserName { get; private set; } = "";
        public int AuthVersion { get; private set; }
        public bool SessionVerified { get; private set; }
        public bool LastPersistClearSucceeded { get; private set; } = true;
        public bool HasPendingPersistedClear => persistedClearPending;
        public IReadOnlyList<BilibiliFavFolder> FavoriteFolders => favoriteFolders;
#if UNITY_EDITOR
        public string GetPersistedDedeUserIdForTest() => GetCookieValue(cookies, "DedeUserID");
        public void ResetNavCacheForTest()
        {
            lastNavJson = null;
            lastNavHttpCode = 0;
            lastNavFetchedAt = -99999f;
            lastNavAuthVersion = -1;
            lastNavResultJson = null;
            lastNavResultHttpCode = 0;
            lastNavResultAuthVersion = -1;
        }
#endif

        /// <summary>
        /// Optional test/preview override origin (e.g. from ABPLAYER_PREVIEW_BILI_ORIGIN).
        /// Always empty in release builds unless explicitly configured for testing.
        /// </summary>
        internal string PreviewOriginOverride { get; set; }

        public event Action AuthChanged;

        sealed class ViewInfo
        {
            public string Bvid = "";
            public long Aid;
            public long DefaultCid;
            public long SeasonId;
            public long ActiveEpId;
            public long RedirectEpId;
            public bool IsPgc;
            public string Title = "";
            public string Author = "";
            public long AuthorMid;
            public string CoverUrl = "";
            public string AvatarUrl = "";
            public double DurationSeconds;
            public string Description = "";
            public BilibiliMediaStats Stats;
            public readonly List<PlaybackPartInfo> Parts = new();
            public readonly Dictionary<long, (long aid, string bvid)> EpisodeMeta = new();
        }

        internal BilibiliClient(NetworkManager network)
        {
            this.network = network;
            LoadPersistedCookies();
            if (HasAuthCookie(cookies))
            {
                // Preserve offline availability until /x/web-interface/nav confirms or revokes.
                LoggedIn = true;
                string uidStr = GetCookieValue(cookies, "DedeUserID");
                if (long.TryParse(uidStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedMid) && parsedMid > 0)
                    Mid = parsedMid;
                UserName = Mid > 0 ? "UID " + Mid : "B站用户";
            }
        }

        public string ResolveApiOrigin() => ApiOrigin;

        string ResolvePreviewOrigin()
        {
            string candidate = PreviewOriginOverride;
#if UNITY_ANDROID && DEVELOPMENT_BUILD && !UNITY_EDITOR
            // Android replays have no host environment variables. Keep all three
            // fixture clients on the same private loopback session from startup.
            if (!string.IsNullOrEmpty(XrReplay.FixtureOrigin))
                candidate = XrReplay.FixtureOrigin;
#endif
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (string.IsNullOrWhiteSpace(candidate))
                candidate = Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_BILI_ORIGIN");
#endif
            if (string.IsNullOrWhiteSpace(candidate)) return "";
            if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri)) return "";
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return "";
            return uri.GetLeftPart(UriPartial.Authority);
        }

        bool IsPreviewMode => !string.IsNullOrEmpty(ResolvePreviewOrigin());
        string ApiOrigin => IsPreviewMode ? ResolvePreviewOrigin() : DefaultApiOrigin;
        string AppOrigin => IsPreviewMode ? ResolvePreviewOrigin() : DefaultAppOrigin;
        string SuggestOrigin => IsPreviewMode ? ResolvePreviewOrigin() : DefaultSuggestOrigin;
        string PassportOrigin => IsPreviewMode ? ResolvePreviewOrigin() : DefaultPassportOrigin;

        bool IsAllowedApiUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;
            string preview = ResolvePreviewOrigin();
            if (!string.IsNullOrEmpty(preview) &&
                string.Equals(uri.GetLeftPart(UriPartial.Authority), preview, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;
            string host = (uri.Host ?? "").ToLowerInvariant();
            return host == "bilibili.com" || host.EndsWith(".bilibili.com", StringComparison.Ordinal) ||
                   host == "b23.tv" || host.EndsWith(".b23.tv", StringComparison.Ordinal) ||
                   host == "bili2233.cn" || host.EndsWith(".bili2233.cn", StringComparison.Ordinal);
        }

        bool IsAllowedSubtitleUrl(string url)
        {
            if (IsAllowedApiUrl(url)) return true;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;
            string host = (uri.Host ?? "").ToLowerInvariant();
            return host == "hdslb.com" || host.EndsWith(".hdslb.com", StringComparison.Ordinal);
        }

        bool IsAllowedMediaUrl(string rawUrl) =>
            BilibiliMediaUrlRules.IsAllowedMediaUrl(rawUrl, ResolvePreviewOrigin());

        public static string NormalizeImageUrl(string rawUrl)
        {
            string u = (rawUrl ?? "").Trim();
            if (u.Length == 0) return "";
            if (u.StartsWith("//", StringComparison.Ordinal))
                u = "https:" + u;
            else if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                     Uri.TryCreate(u, UriKind.Absolute, out var parsed))
            {
                string host = (parsed.Host ?? "").ToLowerInvariant();
                if (host == "hdslb.com" || host.EndsWith(".hdslb.com", StringComparison.Ordinal) ||
                    host == "bilibili.com" || host.EndsWith(".bilibili.com", StringComparison.Ordinal))
                    u = "https://" + u.Substring("http://".Length);
            }
            return u;
        }

        static Dictionary<string, string> CreateMediaHeaders() => new(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = DefaultReferer,
            ["User-Agent"] = DefaultUserAgent,
            ["Origin"] = DefaultOriginHeader
        };

        // ---------------------------------------------------------------------
        // Encrypted Cookie Persistence (Android Keystore + Editor fallback)
        // ---------------------------------------------------------------------

        bool UseInMemoryCookiesOnly => IsPreviewMode || (network != null && network.Connections.IsPreview);

        static string EditorCookiePath => Path.Combine(Application.persistentDataPath, "bili_cookie_jar_editor.json");

        static bool IsVisitorCookieName(string name) =>
            !string.IsNullOrEmpty(name) &&
            (name.Equals("buvid3", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("buvid4", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("b_nut", StringComparison.OrdinalIgnoreCase));

        List<BilibiliCookieEntry> SnapshotCookies()
        {
            var copy = new List<BilibiliCookieEntry>(cookies.Count);
            for (int i = 0; i < cookies.Count; i++)
            {
                var c = cookies[i];
                if (c != null) copy.Add(c);
            }
            return copy;
        }

        static bool TryReadInt(JToken tok, out int value)
        {
            value = 0;
            if (!TryReadLong(tok, out long raw)) return false;
            if (raw >= int.MinValue && raw <= int.MaxValue)
            {
                value = (int)raw;
                return true;
            }
            return false;
        }

        static bool TryReadLong(JToken tok, out long value)
        {
            value = 0L;
            if (tok == null || tok.Type != JTokenType.Integer) return false;
            try
            {
                value = tok.Value<long>();
                return true;
            }
            catch
            {
                return false;
            }
        }

        static bool TryReadBool(JToken tok, out bool value)
        {
            value = false;
            if (tok != null && tok.Type == JTokenType.Boolean)
            {
                value = (bool)tok;
                return true;
            }
            return false;
        }

        static string TryReadString(JToken tok, string fallback = "")
        {
            return tok != null && tok.Type == JTokenType.String ? ((string)tok ?? fallback) : fallback;
        }

        static bool TryParseVerifiedNav(JObject nav, long statusCode, out JObject data, out long mid)
        {
            data = null;
            mid = 0L;
            if (nav == null || statusCode != 200) return false;
            if (!TryReadInt(nav["code"], out int code) || code != 0) return false;
            var d = nav["data"] as JObject;
            if (d == null) return false;
            if (!TryReadBool(d["isLogin"], out bool isLogin) || !isLogin) return false;
            if (!TryReadLong(d["mid"], out long parsedMid) || parsedMid <= 0L) return false;
            data = d;
            mid = parsedMid;
            return true;
        }

        void LoadPersistedCookies()
        {
            cookies.Clear();
            persistedCookieStoreUncertain = false;
            if (UseInMemoryCookiesOnly) return;
            string json = "";
#if UNITY_ANDROID && !UNITY_EDITOR
            string loadStatus = AndroidLoadCookieJarWithStatus(out json);
            if (string.Equals(loadStatus, "transient_error", StringComparison.Ordinal))
            {
                persistedCookieStoreUncertain = true;
                Debug.LogWarning("[BiliAuth] load_jar uncertain=true reason=keystore_transient");
                return;
            }
#else
            try
            {
                string path = EditorCookiePath;
                if (File.Exists(path)) json = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                persistedCookieStoreUncertain = true;
                Debug.LogWarning($"[BiliAuth] load_jar_file_failed err={ex.GetType().Name}");
                json = "";
                return;
            }
#endif
            if (string.IsNullOrWhiteSpace(json))
            {
                Debug.Log("[BiliAuth] load_jar empty=true");
                return;
            }
            try
            {
                // Explicit JArray parsing avoids reflection-based List<T> deserialization issues under IL2CPP.
                var arr = JArray.Parse(json);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                int expiredSkipped = 0;
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject obj) continue;
                    string name = (string)obj["name"] ?? "";
                    string value = (string)obj["value"] ?? "";
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(value))
                        continue;
                    long exp = TryReadLong(obj["expiresAtEpochSec"], out long parsedExp) ? parsedExp : 0L;
                    if (exp > 0 && exp <= now)
                    {
                        expiredSkipped++;
                        continue;
                    }
                    string domain = (string)obj["domain"];
                    string path = (string)obj["path"];
                    bool sec = TryReadBool(obj["secure"], out bool parsedSec) && parsedSec;
                    UpsertCookie(cookies, new BilibiliCookieEntry
                    {
                        name = name,
                        value = value,
                        domain = string.IsNullOrWhiteSpace(domain) ? ".bilibili.com" : domain,
                        path = string.IsNullOrWhiteSpace(path) ? "/" : path,
                        secure = sec,
                        expiresAtEpochSec = exp
                    });
                }
                bool hasAuth = HasAuthCookie(cookies);
                if (!hasAuth)
                    cookies.RemoveAll(c => c != null && BilibiliAppFeedRules.IsInternalTokenCookie(c.name, c.domain));
                if (hasAuth)
                    UnityWebRequest.ClearCookieCache();
                Debug.Log($"[BiliAuth] load_jar entries={cookies.Count} hasAuth={hasAuth} expiredSkipped={expiredSkipped}");
            }
            catch (Exception ex)
            {
                persistedCookieStoreUncertain = true;
                Debug.LogWarning($"[BiliAuth] load_jar_parse_failed err={ex.GetType().Name}");
                cookies.Clear();
            }
        }

        bool FlushPendingPersistedClear()
        {
            if (!persistedClearPending) return true;
            if (ClearPersistedCookies())
            {
                persistedClearPending = false;
                persistedCookieStoreUncertain = false;
                LastPersistClearSucceeded = true;
                return true;
            }
            return false;
        }

        bool SavePersistedCookies(List<BilibiliCookieEntry> candidate = null, bool allowOverwriteUncertain = false)
        {
            if (UseInMemoryCookiesOnly) return true;
            if (persistedClearPending && candidate == null)
            {
                if (!FlushPendingPersistedClear())
                    return false;
            }
            if (persistedCookieStoreUncertain && candidate == null && !allowOverwriteUncertain)
            {
                // Never let background visitor cookie saves (buvid3/b_nut) clobber an unread valid Keystore vault.
                Debug.LogWarning("[BiliAuth] save_jar_skipped reason=store_uncertain");
                return false;
            }
            var jar = candidate ?? cookies;
            PruneExpiredCookies(jar);
            var validArr = new JArray();
            for (int i = 0; i < jar.Count; i++)
            {
                var c = jar[i];
                if (c == null || string.IsNullOrWhiteSpace(c.name) || string.IsNullOrEmpty(c.value))
                    continue;
                validArr.Add(new JObject
                {
                    ["name"] = c.name,
                    ["value"] = c.value,
                    ["domain"] = string.IsNullOrWhiteSpace(c.domain) ? ".bilibili.com" : c.domain,
                    ["path"] = string.IsNullOrWhiteSpace(c.path) ? "/" : c.path,
                    ["secure"] = c.secure,
                    ["expiresAtEpochSec"] = c.expiresAtEpochSec
                });
            }
            if (validArr.Count == 0)
            {
                if (candidate != null) return false;
                bool cleared = ClearPersistedCookies();
                if (cleared)
                {
                    persistedCookieStoreUncertain = false;
                    persistedClearPending = false;
                    LastPersistClearSucceeded = true;
                }
                else
                {
                    persistedClearPending = true;
                    LastPersistClearSucceeded = false;
                }
                return cleared;
            }
            string json = validArr.ToString(Formatting.None);
            bool saved;
#if UNITY_ANDROID && !UNITY_EDITOR
            saved = AndroidSaveCookieJar(json);
#else
            try
            {
                string path = EditorCookiePath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, json, new UTF8Encoding(false));
                saved = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BiliAuth] save_jar_file_failed err={ex.GetType().Name}");
                saved = false;
            }
#endif
            if (saved)
            {
                persistedCookieStoreUncertain = false;
                persistedClearPending = false;
                LastPersistClearSucceeded = true;
            }
            return saved;
        }

        bool ClearPersistedCookies()
        {
            if (UseInMemoryCookiesOnly) return true;
#if UNITY_ANDROID && !UNITY_EDITOR
            return AndroidClearCookieJar();
#else
            try
            {
                string path = EditorCookiePath;
                if (File.Exists(path)) File.WriteAllText(path, "[]", new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BiliAuth] clear_jar_file_failed err={ex.GetType().Name}");
                return false;
            }
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static AndroidJavaClass bridgeClass;
        static AndroidJavaClass BridgeClass => bridgeClass ??= new AndroidJavaClass("com.abplayer.xr.BiliAccountBridge");

        static AndroidJavaObject CurrentActivity()
        {
            using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            return player.GetStatic<AndroidJavaObject>("currentActivity");
        }

        static string AndroidLoadCookieJarWithStatus(out string json)
        {
            json = "";
            try
            {
                using var act = CurrentActivity();
                if (act == null)
                {
                    Debug.LogWarning("[BiliAuth] load_jar_no_activity");
                    return "transient_error";
                }
                string raw = BridgeClass.CallStatic<string>("loadCookieJarStatusJson", act) ?? "";
                if (string.IsNullOrWhiteSpace(raw))
                    return "transient_error";
                var obj = JObject.Parse(raw);
                string st = ((string)obj["status"] ?? "transient_error").Trim();
                json = (string)obj["json"] ?? "";
                return st;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BiliAuth] load_jar_jni_failed err={ex.GetType().Name}");
                return "transient_error";
            }
        }

        static bool AndroidSaveCookieJar(string json)
        {
            try
            {
                using var act = CurrentActivity();
                if (act == null)
                {
                    Debug.LogWarning("[BiliAuth] save_jar_no_activity");
                    return false;
                }
                bool ok = BridgeClass.CallStatic<bool>("saveCookieJarJson", act, json ?? "");
                if (!ok) Debug.LogWarning("[BiliAuth] save_jar_bridge_returned_false");
                return ok;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BiliAuth] save_jar_jni_failed err={ex.GetType().Name}");
                return false;
            }
        }

        static bool AndroidClearCookieJar()
        {
            try
            {
                using var act = CurrentActivity();
                if (act == null)
                {
                    Debug.LogWarning("[BiliAuth] clear_jar_no_activity");
                    return false;
                }
                bool ok = BridgeClass.CallStatic<bool>("clearCookieJar", act);
                if (!ok) Debug.LogWarning("[BiliAuth] clear_jar_bridge_returned_false");
                return ok;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BiliAuth] clear_jar_jni_failed err={ex.GetType().Name}");
                return false;
            }
        }
#endif

        static void PruneExpiredCookies(List<BilibiliCookieEntry> jar)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            for (int i = jar.Count - 1; i >= 0; i--)
            {
                var c = jar[i];
                if (c == null || string.IsNullOrWhiteSpace(c.name) || (c.expiresAtEpochSec > 0 && c.expiresAtEpochSec <= now))
                    jar.RemoveAt(i);
            }
        }

        static bool HasAuthCookie(List<BilibiliCookieEntry> jar) =>
            !string.IsNullOrEmpty(GetCookieValue(jar, "SESSDATA"));

        string GetAppAccessKey() => GetCookieValue(cookies, BilibiliAppFeedRules.InternalAccessKeyName);

        static void UpsertInternalToken(List<BilibiliCookieEntry> jar, string name, string value, long expiresAtEpochSec)
        {
            if (jar == null || string.IsNullOrWhiteSpace(name)) return;
            string trimmed = (value ?? "").Trim();
            UpsertCookie(jar, new BilibiliCookieEntry
            {
                name = name,
                value = trimmed,
                domain = BilibiliAppFeedRules.InternalTokenDomain,
                path = "/",
                secure = true,
                expiresAtEpochSec = expiresAtEpochSec
            });
        }

        string ResolveAppBuvid()
        {
            string b3 = GetCookieValue(cookies, "buvid3");
            if (!string.IsNullOrWhiteSpace(b3))
                return BilibiliAppFeedRules.GenerateAppBuvid(b3);
            if (string.IsNullOrEmpty(fallbackAppBuvid))
                fallbackAppBuvid = BilibiliAppFeedRules.GenerateAppBuvid(Guid.NewGuid().ToString("N"));
            return fallbackAppBuvid;
        }

        static string GenerateAppTraceId() =>
            BilibiliAppFeedRules.GenerateTraceId(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Guid.NewGuid().ToString("N"));

        static string GetCookieValue(List<BilibiliCookieEntry> jar, string name)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            for (int i = 0; i < jar.Count; i++)
            {
                var c = jar[i];
                if (c != null && string.Equals(c.name, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (c.expiresAtEpochSec > 0 && c.expiresAtEpochSec <= now) continue;
                    return c.value ?? "";
                }
            }
            return "";
        }

        static void UpsertCookie(List<BilibiliCookieEntry> jar, BilibiliCookieEntry entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.name)) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            for (int i = jar.Count - 1; i >= 0; i--)
            {
                var cur = jar[i];
                if (string.Equals(cur.name, entry.name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(cur.domain ?? ".bilibili.com", entry.domain ?? ".bilibili.com", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(cur.path ?? "/", entry.path ?? "/", StringComparison.Ordinal))
                {
                    jar.RemoveAt(i);
                }
            }
            if (string.IsNullOrEmpty(entry.value) || (entry.expiresAtEpochSec > 0 && entry.expiresAtEpochSec <= now))
                return;
            jar.Add(entry);
        }

        static BilibiliCookieEntry ParseSetCookie(string rawHeader, string defaultDomain = ".bilibili.com")
        {
            if (string.IsNullOrWhiteSpace(rawHeader)) return null;
            string[] parts = rawHeader.Split(';');
            if (parts.Length == 0) return null;
            int eq = parts[0].IndexOf('=');
            if (eq <= 0) return null;
            string name = parts[0].Substring(0, eq).Trim();
            string value = parts[0].Substring(eq + 1).Trim();
            if (name.Length == 0) return null;
            if (name.Equals("SESSDATA", StringComparison.OrdinalIgnoreCase) && value.IndexOf(',') >= 0)
                value = value.Replace(",", "%2C");

            var entry = new BilibiliCookieEntry
            {
                name = name,
                value = value,
                domain = defaultDomain,
                path = "/",
                secure = false,
                expiresAtEpochSec = 0
            };

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            for (int i = 1; i < parts.Length; i++)
            {
                string attr = parts[i].Trim();
                if (attr.Length == 0) continue;
                int aeq = attr.IndexOf('=');
                string key = (aeq >= 0 ? attr.Substring(0, aeq) : attr).Trim();
                string val = aeq >= 0 ? attr.Substring(aeq + 1).Trim() : "";

                if (key.Equals("Domain", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                {
                    entry.domain = val.StartsWith(".", StringComparison.Ordinal) ? val.ToLowerInvariant() : "." + val.ToLowerInvariant();
                }
                else if (key.Equals("Path", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                {
                    entry.path = val;
                }
                else if (key.Equals("Secure", StringComparison.OrdinalIgnoreCase))
                {
                    entry.secure = true;
                }
                else if (key.Equals("Max-Age", StringComparison.OrdinalIgnoreCase) &&
                         long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long maxAge))
                {
                    entry.expiresAtEpochSec = maxAge <= 0 ? 1L : now + maxAge;
                }
                else if (key.Equals("Expires", StringComparison.OrdinalIgnoreCase) && entry.expiresAtEpochSec == 0 &&
                         DateTimeOffset.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var exp))
                {
                    entry.expiresAtEpochSec = exp.ToUnixTimeSeconds();
                }
            }
            return entry;
        }

        static List<string> SplitCombinedSetCookieHeader(string combined)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(combined)) return result;
            int start = 0;
            bool inExpires = false;
            for (int i = 0; i < combined.Length; i++)
            {
                char c = combined[i];
                if (c == ';')
                {
                    inExpires = false;
                    int j = i + 1;
                    while (j < combined.Length && combined[j] == ' ') j++;
                    if (j + 8 <= combined.Length &&
                        string.Compare(combined, j, "expires=", 0, 8, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        inExpires = true;
                    }
                }
                else if (c == ',' && !inExpires)
                {
                    int nextEq = combined.IndexOf('=', i + 1);
                    int nextSemi = combined.IndexOf(';', i + 1);
                    if (nextEq > i + 1 && (nextSemi < 0 || nextEq < nextSemi))
                    {
                        string slice = combined.Substring(start, i - start).Trim();
                        if (slice.Length > 0) result.Add(slice);
                        start = i + 1;
                    }
                }
            }
            string tail = combined.Substring(start).Trim();
            if (tail.Length > 0) result.Add(tail);
            return result;
        }

        string BuildCookieHeaderForUrl(string url, List<BilibiliCookieEntry> jar)
        {
            if (jar == null || jar.Count == 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return "";
            PruneExpiredCookies(jar);
            string host = (uri.Host ?? "").ToLowerInvariant();
            string reqPath = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
            bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            bool previewHost = IsPreviewMode &&
                string.Equals(uri.GetLeftPart(UriPartial.Authority), ResolvePreviewOrigin(), StringComparison.OrdinalIgnoreCase);

            var sb = new StringBuilder();
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < jar.Count; i++)
            {
                var c = jar[i];
                if (c == null || string.IsNullOrWhiteSpace(c.name) || string.IsNullOrEmpty(c.value)) continue;
                if (BilibiliAppFeedRules.IsInternalTokenCookie(c.name, c.domain)) continue;
                if (c.secure && !isHttps && !previewHost) continue;
                string dom = (c.domain ?? ".bilibili.com").TrimStart('.').ToLowerInvariant();
                bool domainMatch = previewHost || host == dom || host.EndsWith("." + dom, StringComparison.Ordinal);
                if (!domainMatch) continue;
                string cPath = string.IsNullOrEmpty(c.path) ? "/" : c.path;
                if (!reqPath.StartsWith(cPath, StringComparison.Ordinal)) continue;
                if (!emitted.Add(c.name)) continue;
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(c.name).Append('=').Append(c.value);
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------------
        // HTTP Helpers (Zero Sensitive Logging, Strict HTTPS on real Bilibili)
        // ---------------------------------------------------------------------

        static string SafeRouteForDebug(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) ? (uri.AbsolutePath ?? "/") : "/unknown";

#if UNITY_ANDROID && !UNITY_EDITOR
        static string SerializeExtraHeadersJson(Dictionary<string, string> extraHeaders)
        {
            if (extraHeaders == null || extraHeaders.Count == 0) return "";
            var obj = new JObject();
            foreach (var kv in extraHeaders)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                obj[kv.Key.Trim()] = kv.Value;
            }
            return obj.Count > 0 ? obj.ToString(Formatting.None) : "";
        }

        IEnumerator RunAndroidBridgeHttpRequest(
            string method,
            string url,
            string cookieHeader,
            string origin,
            string formBody,
            bool binaryResponse,
            int timeoutSec,
            bool trackInteractiveAuth,
            Action<JObject> done,
            string refererOverride = null,
            string userAgentOverride = null,
            Dictionary<string, string> extraHeaders = null)
        {
            long reqId = 0;
            int timeoutMs = Math.Max(2000, Math.Min(30000, timeoutSec * 1000));
            string effectiveReferer = refererOverride != null ? refererOverride : DefaultReferer;
            string effectiveUserAgent = !string.IsNullOrEmpty(userAgentOverride) ? userAgentOverride : DefaultUserAgent;
            string extraHeadersJson = SerializeExtraHeadersJson(extraHeaders);
            try
            {
                reqId = string.IsNullOrEmpty(extraHeadersJson)
                    ? BridgeClass.CallStatic<long>(
                        "startHttpRequest",
                        method ?? "GET",
                        url ?? "",
                        cookieHeader ?? "",
                        effectiveUserAgent,
                        effectiveReferer,
                        origin ?? "",
                        formBody ?? "",
                        binaryResponse,
                        timeoutMs)
                    : BridgeClass.CallStatic<long>(
                        "startHttpRequestWithHeaders",
                        method ?? "GET",
                        url ?? "",
                        cookieHeader ?? "",
                        effectiveUserAgent,
                        effectiveReferer,
                        origin ?? "",
                        formBody ?? "",
                        binaryResponse,
                        timeoutMs,
                        extraHeadersJson);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BiliAuth] android_http_start_failed method={method} err={ex.GetType().Name}");
                reqId = 0;
            }
            if (reqId <= 0)
            {
                done?.Invoke(null);
                yield break;
            }

            int opGenSnap = authOpGeneration;
            if (trackInteractiveAuth)
                activeAndroidAuthReqIds.Add(reqId);
            string rawResult = "";
            bool completed = false;
            float deadline = Time.unscaledTime + Math.Max(12f, timeoutSec + 4f);
            try
            {
                while (Time.unscaledTime < deadline)
                {
                    if (trackInteractiveAuth && (opGenSnap != authOpGeneration || !activeAndroidAuthReqIds.Contains(reqId)))
                    {
                        rawResult = "";
                        break;
                    }
                    try { rawResult = BridgeClass.CallStatic<string>("pollHttpGetResult", reqId) ?? ""; }
                    catch { rawResult = ""; break; }
                    if (!string.IsNullOrEmpty(rawResult))
                    {
                        completed = true;
                        break;
                    }
                    yield return null;
                }
            }
            finally
            {
                if (trackInteractiveAuth) activeAndroidAuthReqIds.Remove(reqId);
                if (!completed)
                {
                    try { BridgeClass.CallStatic("cancelHttpGet", reqId); } catch { }
                }
            }

            JObject wrapper = null;
            if (!string.IsNullOrEmpty(rawResult))
            {
                try { wrapper = JObject.Parse(rawResult); } catch { }
            }
            done?.Invoke(wrapper);
        }
#endif

#if !UNITY_ANDROID || UNITY_EDITOR
        static bool IsRestrictedExtraHeader(string key) =>
            key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Expect", StringComparison.OrdinalIgnoreCase);

        static void ApplyExtraHeaders(UnityWebRequest req, Dictionary<string, string> extraHeaders)
        {
            if (req == null || extraHeaders == null) return;
            foreach (var kv in extraHeaders)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                string k = kv.Key.Trim();
                if (IsRestrictedExtraHeader(k)) continue;
                try { req.SetRequestHeader(k, kv.Value); } catch { }
            }
        }
#endif

        IEnumerator SendJsonGet(
            string url,
            Action<JObject, long, List<string>, string> done,
            List<BilibiliCookieEntry> cookieJarOverride = null,
            bool captureSetCookies = false,
            int timeoutSec = 10,
            bool trackAsInteractiveAuth = false,
            string refererOverride = null,
            string userAgentOverride = null,
            Dictionary<string, string> extraHeaders = null,
            bool sendCookies = true)
        {
            if (!IsAllowedApiUrl(url))
            {
                done?.Invoke(null, 0, null, "B站接口地址不符合安全策略");
                yield break;
            }

            var activeJar = cookieJarOverride ?? cookies;
            string cookieHeader = sendCookies ? BuildCookieHeaderForUrl(url, activeJar) : "";
            string effectiveReferer = refererOverride != null ? refererOverride : DefaultReferer;
            string effectiveUserAgent = !string.IsNullOrEmpty(userAgentOverride) ? userAgentOverride : DefaultUserAgent;
#if ABPLAYER_FIELD_DEBUG
            long startedTs = System.Diagnostics.Stopwatch.GetTimestamp();
            string safeRoute = SafeRouteForDebug(url);
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
            // Always route Android Bilibili API traffic through Java HttpURLConnection (BiliAccountBridge)
            // so Unity 6 libcurl's CurlCookieCache can never prepend a guest sid Cookie header before SESSDATA.
            JObject wrapper = null;
            yield return RunAndroidBridgeHttpRequest(
                "GET", url, cookieHeader, "", "", binaryResponse: false, timeoutSec, trackAsInteractiveAuth, w => wrapper = w,
                refererOverride: effectiveReferer, userAgentOverride: effectiveUserAgent, extraHeaders: extraHeaders);

            long statusCode = (long?)wrapper?["statusCode"] ?? 0;
            bool wrapperOk = (bool?)wrapper?["ok"] == true;
            string body = (string)wrapper?["body"] ?? "";
            string err = (string)wrapper?["error"] ?? (wrapper == null ? "android_bridge_unavailable" : "");
            var setCookieList = new List<string>();
            if (wrapper?["setCookies"] is JArray scArr)
            {
                foreach (var t in scArr)
                {
                    string s = (string)t;
                    if (!string.IsNullOrEmpty(s)) setCookieList.Add(s);
                }
            }
            JObject parsed = null;
            if (wrapperOk && statusCode >= 200 && statusCode < 300 && !string.IsNullOrWhiteSpace(body))
            {
                try { parsed = JObject.Parse(body); } catch { }
            }
            bool bridgeOk = wrapperOk && statusCode >= 200 && statusCode < 300 && parsed != null;
            if (!bridgeOk && string.IsNullOrEmpty(err))
                err = statusCode > 0 ? $"http_{statusCode}" : "request_failed";
#if ABPLAYER_FIELD_DEBUG
            long elapsedMs = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            FieldDebug.FieldDebugRecorder.RecordHttp("bilibili", "GET", safeRoute, statusCode, elapsedMs, bridgeOk, err);
#endif
            done?.Invoke(bridgeOk ? parsed : null, statusCode, setCookieList, err);
            yield break;
#else
            using var req = UnityWebRequest.Get(url);
            req.timeout = timeoutSec;
            req.redirectLimit = 0;
            req.SetRequestHeader("User-Agent", effectiveUserAgent);
            if (!string.IsNullOrEmpty(effectiveReferer))
                req.SetRequestHeader("Referer", effectiveReferer);
            if (!string.IsNullOrEmpty(cookieHeader))
                req.SetRequestHeader("Cookie", cookieHeader);
            ApplyExtraHeaders(req, extraHeaders);

            yield return req.SendWebRequest();

            long code = req.responseCode;
            JObject json = null;
            string raw = req.downloadHandler?.text;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { json = JObject.Parse(raw); }
                catch (JsonException) { }
            }

            List<string> parsedSetCookies = null;
            if (captureSetCookies)
            {
                string scRaw = req.GetResponseHeader("Set-Cookie");
                if (!string.IsNullOrEmpty(scRaw))
                    parsedSetCookies = SplitCombinedSetCookieHeader(scRaw);
            }

            bool ok = req.result == UnityWebRequest.Result.Success && json != null;
            string errMsg = ok ? "" : (req.error ?? "request_failed");
#if ABPLAYER_FIELD_DEBUG
            long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            FieldDebug.FieldDebugRecorder.RecordHttp("bilibili", "GET", safeRoute, code, ms, ok, errMsg);
#endif
            done?.Invoke(ok ? json : null, code, parsedSetCookies, errMsg);
#endif
        }

        public IEnumerator SendBinaryGet(string url, Action<byte[], long, string> done, int timeoutSec = 10)
        {
            if (!IsAllowedApiUrl(url))
            {
                done?.Invoke(null, 0, "B站接口地址不符合安全策略");
                yield break;
            }

            string cookieHeader = BuildCookieHeaderForUrl(url, cookies);
#if ABPLAYER_FIELD_DEBUG
            long startedTs = System.Diagnostics.Stopwatch.GetTimestamp();
            string safeRoute = SafeRouteForDebug(url);
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
            JObject wrapper = null;
            yield return RunAndroidBridgeHttpRequest(
                "GET", url, cookieHeader, "", "", binaryResponse: true, timeoutSec, trackInteractiveAuth: false, w => wrapper = w);

            long code = (long?)wrapper?["statusCode"] ?? 0;
            bool ok = (bool?)wrapper?["ok"] == true && code >= 200 && code < 300;
            string errMsg = ok ? "" : ((string)wrapper?["error"] ?? (wrapper == null ? "android_bridge_unavailable" : $"http_{code}"));
            byte[] data = null;
            if (ok)
            {
                string b64 = (string)wrapper?["bodyBase64"] ?? "";
                if (string.IsNullOrEmpty(b64))
                {
                    data = Array.Empty<byte>();
                }
                else
                {
                    try { data = Convert.FromBase64String(b64); }
                    catch (FormatException) { ok = false; errMsg = "base64_decode_failed"; }
                }
            }
#if ABPLAYER_FIELD_DEBUG
            long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            FieldDebug.FieldDebugRecorder.RecordHttp("bilibili", "GET", safeRoute, code, ms, ok, errMsg);
#endif
            done?.Invoke(ok ? (data ?? Array.Empty<byte>()) : null, code, errMsg);
            yield break;
#else
            using var req = UnityWebRequest.Get(url);
            req.timeout = timeoutSec;
            req.redirectLimit = 0;
            req.SetRequestHeader("User-Agent", DefaultUserAgent);
            req.SetRequestHeader("Referer", DefaultReferer);
            if (!string.IsNullOrEmpty(cookieHeader))
                req.SetRequestHeader("Cookie", cookieHeader);

            yield return req.SendWebRequest();

            long code = req.responseCode;
            byte[] data = req.downloadHandler?.data;
            bool ok = req.result == UnityWebRequest.Result.Success && code >= 200 && code < 300;
            string errMsg = ok ? "" : (req.error ?? "request_failed");
#if ABPLAYER_FIELD_DEBUG
            long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            FieldDebug.FieldDebugRecorder.RecordHttp("bilibili", "GET", safeRoute, code, ms, ok, errMsg);
#endif
            done?.Invoke(ok ? (data ?? Array.Empty<byte>()) : null, code, errMsg);
#endif
        }

        IEnumerator SendFormPost(
            string url,
            Dictionary<string, string> formFields,
            Action<JObject, long, string> done,
            int timeoutSec = 8)
        {
            var sb = new StringBuilder();
            if (formFields != null)
            {
                bool first = true;
                foreach (var kv in formFields)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (!first) sb.Append('&');
                    first = false;
                    sb.Append(BilibiliWbiSigner.FormUrlEncode(kv.Key));
                    sb.Append('=');
                    sb.Append(BilibiliWbiSigner.FormUrlEncode(kv.Value ?? ""));
                }
            }
            yield return SendRawFormPost(
                url,
                sb.ToString(),
                (j, c, _, e) => done?.Invoke(j, c, e),
                timeoutSec: timeoutSec);
        }

        IEnumerator SendRawFormPost(
            string url,
            string formText,
            Action<JObject, long, List<string>, string> done,
            int timeoutSec = 8,
            bool sendCookies = true,
            bool sendOrigin = true,
            bool captureSetCookies = false,
            bool trackAsInteractiveAuth = false,
            string refererOverride = null,
            string userAgentOverride = null,
            Dictionary<string, string> extraHeaders = null)
        {
            if (!IsAllowedApiUrl(url))
            {
                done?.Invoke(null, 0, null, "B站接口地址不符合安全策略");
                yield break;
            }

            string payload = formText ?? "";
            string cookieHeader = sendCookies ? BuildCookieHeaderForUrl(url, cookies) : "";
            string effectiveReferer = refererOverride != null ? refererOverride : DefaultReferer;
            string effectiveOrigin = sendOrigin ? DefaultOriginHeader : "";
            string effectiveUserAgent = !string.IsNullOrEmpty(userAgentOverride) ? userAgentOverride : DefaultUserAgent;
#if ABPLAYER_FIELD_DEBUG
            long startedTs = System.Diagnostics.Stopwatch.GetTimestamp();
            string safeRoute = SafeRouteForDebug(url);
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
            JObject wrapper = null;
            yield return RunAndroidBridgeHttpRequest(
                "POST", url, cookieHeader, effectiveOrigin, payload, binaryResponse: false, timeoutSec,
                trackInteractiveAuth: trackAsInteractiveAuth, w => wrapper = w,
                refererOverride: effectiveReferer, userAgentOverride: effectiveUserAgent, extraHeaders: extraHeaders);

            long code = (long?)wrapper?["statusCode"] ?? 0;
            bool wrapperOk = (bool?)wrapper?["ok"] == true;
            string raw = (string)wrapper?["body"] ?? "";
            var setCookieList = new List<string>();
            if (captureSetCookies && wrapper?["setCookies"] is JArray scArr)
            {
                foreach (var t in scArr)
                {
                    string s = (string)t;
                    if (!string.IsNullOrEmpty(s)) setCookieList.Add(s);
                }
            }
            JObject json = null;
            if (wrapperOk && code >= 200 && code < 300 && !string.IsNullOrWhiteSpace(raw))
            {
                try { json = JObject.Parse(raw); }
                catch (JsonException) { }
            }
            bool ok = wrapperOk && code >= 200 && code < 300;
            string errMsg = ok ? "" : ((string)wrapper?["error"] ?? (wrapper == null ? "android_bridge_unavailable" : $"http_{code}"));
#if ABPLAYER_FIELD_DEBUG
            long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            FieldDebug.FieldDebugRecorder.RecordHttp("bilibili", "POST", safeRoute, code, ms, ok, errMsg);
#endif
            done?.Invoke(ok ? json : null, code, setCookieList, errMsg);
            yield break;
#else
            byte[] bodyBytes = Encoding.UTF8.GetBytes(payload);
            using var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST)
            {
                uploadHandler = new UploadHandlerRaw(bodyBytes),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = timeoutSec,
                redirectLimit = 0
            };
            req.SetRequestHeader("Content-Type", "application/x-www-form-urlencoded");
            req.SetRequestHeader("User-Agent", effectiveUserAgent);
            if (!string.IsNullOrEmpty(effectiveReferer))
                req.SetRequestHeader("Referer", effectiveReferer);
            if (!string.IsNullOrEmpty(effectiveOrigin))
                req.SetRequestHeader("Origin", effectiveOrigin);
            if (!string.IsNullOrEmpty(cookieHeader))
                req.SetRequestHeader("Cookie", cookieHeader);
            ApplyExtraHeaders(req, extraHeaders);

            yield return req.SendWebRequest();

            long code = req.responseCode;
            JObject json = null;
            string raw = req.downloadHandler?.text;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { json = JObject.Parse(raw); }
                catch (JsonException) { }
            }
            List<string> parsedSetCookies = null;
            if (captureSetCookies)
            {
                string scRaw = req.GetResponseHeader("Set-Cookie");
                if (!string.IsNullOrEmpty(scRaw))
                    parsedSetCookies = SplitCombinedSetCookieHeader(scRaw);
            }
            bool ok = req.result == UnityWebRequest.Result.Success && code >= 200 && code < 300;
            string errMsg = ok ? "" : (req.error ?? "request_failed");
#if ABPLAYER_FIELD_DEBUG
            long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            FieldDebug.FieldDebugRecorder.RecordHttp("bilibili", "POST", safeRoute, code, ms, ok, errMsg);
#endif
            done?.Invoke(ok ? json : null, code, parsedSetCookies, errMsg);
#endif
        }

        // ---------------------------------------------------------------------
        // Visitor Identity (buvid3 / buvid4 / b_nut) & WBI Key Management
        // ---------------------------------------------------------------------

        public IEnumerator EnsureVisitorCookies()
        {
            FlushPendingPersistedClear();
            if (spiInFlight)
            {
                float waitDeadline = Time.unscaledTime + 15f;
                while (spiInFlight && Time.unscaledTime < waitDeadline) yield return null;
            }

            bool hasBuvid3 = !string.IsNullOrEmpty(GetCookieValue(cookies, "buvid3"));
            bool hasBNut = !string.IsNullOrEmpty(GetCookieValue(cookies, "b_nut"));
            if (hasBuvid3)
            {
                if (!hasBNut)
                {
                    UpsertCookie(cookies, new BilibiliCookieEntry
                    {
                        name = "b_nut",
                        value = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                        domain = ".bilibili.com",
                        path = "/"
                    });
                    SavePersistedCookies();
                }
                yield break;
            }
            if (Time.unscaledTime - lastSpiFailureAt < SpiRetryCooldownSeconds)
                yield break;

            // Host the SPI fetch on the persistent NetworkManager MonoBehaviour so caller StopCoroutine
            // (e.g. SubtitleController / DanmakuController switching feeds) can NEVER skip finally and deadlock spiInFlight.
            if (network != null)
            {
                if (!spiInFlight)
                {
                    spiInFlight = true;
                    network.StartCoroutine(RunSpiFetchHostRoutine());
                }
                float waitDeadline = Time.unscaledTime + 15f;
                while (spiInFlight && Time.unscaledTime < waitDeadline) yield return null;
                yield break;
            }

            spiInFlight = true;
            yield return RunSpiFetchHostRoutine();
        }

        IEnumerator RunSpiFetchHostRoutine()
        {
            try
            {
                string spiUrl = ApiOrigin + "/x/frontend/finger/spi";
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    JObject json = null;
                    yield return SendJsonGet(spiUrl, (j, _, __, ___) => json = j, timeoutSec: 6);
                    var data = json?["data"] as JObject;
                    string b3 = (string)data?["b_3"] ?? "";
                    string b4 = (string)data?["b_4"] ?? "";
                    if (!string.IsNullOrWhiteSpace(b3))
                    {
                        UpsertCookie(cookies, new BilibiliCookieEntry { name = "buvid3", value = b3.Trim(), domain = ".bilibili.com", path = "/" });
                        if (!string.IsNullOrWhiteSpace(b4))
                            UpsertCookie(cookies, new BilibiliCookieEntry { name = "buvid4", value = b4.Trim(), domain = ".bilibili.com", path = "/" });
                        if (string.IsNullOrEmpty(GetCookieValue(cookies, "b_nut")))
                        {
                            UpsertCookie(cookies, new BilibiliCookieEntry
                            {
                                name = "b_nut",
                                value = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                                domain = ".bilibili.com",
                                path = "/"
                            });
                        }
                        SavePersistedCookies();
                        yield break;
                    }
                    if (attempt == 0) yield return new WaitForSecondsRealtime(0.4f);
                }
                lastSpiFailureAt = Time.unscaledTime;
            }
            finally
            {
                spiInFlight = false;
            }
        }

        public void InvalidateWbiKeys()
        {
            wbiImgKey = "";
            wbiSubKey = "";
            wbiFetchedAt = -99999f;
        }

        IEnumerator FetchNavDeduplicated(bool forceRefresh, Action<JObject, long> done, int timeoutSec = 8)
        {
            if (navInFlight)
            {
                float waitDeadline = Time.unscaledTime + Math.Max(12f, timeoutSec + 4f);
                while (navInFlight && Time.unscaledTime < waitDeadline) yield return null;
                if (!forceRefresh && lastNavAuthVersion == AuthVersion && lastNavJson != null &&
                    (Time.unscaledTime - lastNavFetchedAt) < 10f)
                {
                    done?.Invoke(lastNavJson, lastNavHttpCode);
                    yield break;
                }
            }
            else if (!forceRefresh && lastNavAuthVersion == AuthVersion && lastNavJson != null &&
                     (Time.unscaledTime - lastNavFetchedAt) < 10f)
            {
                done?.Invoke(lastNavJson, lastNavHttpCode);
                yield break;
            }

            // Host /nav on the persistent NetworkManager MonoBehaviour so caller StopCoroutine can never deadlock navInFlight.
            if (network != null)
            {
                if (!navInFlight)
                {
                    navInFlight = true;
                    network.StartCoroutine(RunNavFetchHostRoutine(timeoutSec));
                }
                float waitDeadline = Time.unscaledTime + Math.Max(12f, timeoutSec + 4f);
                while (navInFlight && Time.unscaledTime < waitDeadline) yield return null;
                done?.Invoke(lastNavResultAuthVersion == AuthVersion ? lastNavResultJson : null, lastNavResultHttpCode);
                yield break;
            }

            navInFlight = true;
            yield return RunNavFetchHostRoutine(timeoutSec);
            done?.Invoke(lastNavResultAuthVersion == AuthVersion ? lastNavResultJson : null, lastNavResultHttpCode);
        }

        void CacheVerifiedNav(JObject nav, long statusCode)
        {
            if (nav == null || statusCode != 200) return;
            lastNavHttpCode = statusCode;
            lastNavJson = nav;
            lastNavFetchedAt = Time.unscaledTime;
            lastNavAuthVersion = AuthVersion;
            lastNavResultHttpCode = statusCode;
            lastNavResultJson = nav;
            lastNavResultAuthVersion = AuthVersion;
            UpdateWbiKeysFromNavData(nav["data"] as JObject);
        }

        IEnumerator RunNavFetchHostRoutine(int timeoutSec)
        {
            JObject json = null;
            long statusCode = 0;
            try
            {
                int authSnap = AuthVersion;
                yield return SendJsonGet(ApiOrigin + "/x/web-interface/nav", (j, c, _, __) => { json = j; statusCode = c; }, timeoutSec: timeoutSec);
                if (authSnap == AuthVersion)
                {
                    lastNavResultHttpCode = statusCode;
                    lastNavResultJson = json;
                    lastNavResultAuthVersion = AuthVersion;
                    if (json != null)
                    {
                        var navData = json["data"] as JObject;
                        UpdateWbiKeysFromNavData(navData);
                        // Advance navVerifiedEpoch atomically on fresh verified /nav BEFORE releasing navInFlight
                        // so a concurrent older confirmation coroutine resuming on the same frame sees fresh evidence.
                        if (TryParseVerifiedNav(json, statusCode, out _, out _))
                            navVerifiedEpoch++;
                        // Only cache verified healthy code==0 responses for 10s dedup; never cache -101,
                        // guest isLogin==false when auth cookies exist, or risk-control responses so a later
                        // VerifyPersistedSession never treats a stale failure as fresh first evidence.
                        bool cacheableCode = statusCode == 200 && TryReadInt(json["code"], out int navCode) && navCode == 0;
                        bool cacheableLogin = !HasAuthCookie(cookies) ||
                            (TryReadBool(navData?["isLogin"], out bool navIsLogin) && navIsLogin);
                        if (cacheableCode && cacheableLogin)
                        {
                            lastNavHttpCode = statusCode;
                            lastNavJson = json;
                            lastNavFetchedAt = Time.unscaledTime;
                            lastNavAuthVersion = AuthVersion;
                        }
                        else
                        {
                            lastNavJson = null;
                            lastNavAuthVersion = -1;
                        }
                    }
                    else
                    {
                        lastNavJson = null;
                        lastNavAuthVersion = -1;
                    }
                }
            }
            finally
            {
                navInFlight = false;
            }
        }

        IEnumerator EnsureWbiMixinKey(bool forceRefresh, Action<string> done)
        {
            if (navInFlight)
            {
                float waitDeadline = Time.unscaledTime + 12f;
                while (navInFlight && Time.unscaledTime < waitDeadline) yield return null;
            }
            float now = Time.unscaledTime;
            if (!forceRefresh && !string.IsNullOrEmpty(wbiImgKey) && !string.IsNullOrEmpty(wbiSubKey) &&
                (now - wbiFetchedAt) < WbiTtlSeconds)
            {
                done?.Invoke(BilibiliWbiSigner.ComputeMixinKey(wbiImgKey, wbiSubKey));
                yield break;
            }

            JObject json = null;
            long navStatus = 0;
            yield return FetchNavDeduplicated(forceRefresh, (j, c) => { json = j; navStatus = c; }, timeoutSec: 6);
            var data = json?["data"] as JObject;
            string mixin = UpdateWbiKeysFromNavData(data);
            if (string.IsNullOrEmpty(mixin) && !string.IsNullOrEmpty(wbiImgKey) && !string.IsNullOrEmpty(wbiSubKey))
                mixin = BilibiliWbiSigner.ComputeMixinKey(wbiImgKey, wbiSubKey);

            if (LoggedIn && TryParseVerifiedNav(json, navStatus, out var verifiedData, out _))
            {
                SyncVerifiedNavIdentity(verifiedData);
            }
            done?.Invoke(mixin);
        }

        void SyncVerifiedNavIdentity(JObject data)
        {
            if (data == null) return;
            if (!TryReadLong(data["mid"], out long mid) || mid <= 0L) return;
            navVerifiedEpoch++;
            bool vip = ParseIsVip(data);
            string uname = ((string)data["uname"] ?? "").Trim();
            bool midChanged = Mid != mid;
            bool vipChanged = IsVip != vip;
            bool nameChanged = !string.IsNullOrEmpty(uname) && UserName != uname;

            if (midChanged)
            {
                string verifiedMidStr = mid.ToString(CultureInfo.InvariantCulture);
                string existingUid = GetCookieValue(cookies, "DedeUserID");
                if (!string.Equals(existingUid, verifiedMidStr, StringComparison.Ordinal))
                {
                    if (!string.IsNullOrEmpty(existingUid))
                    {
                        cookies.RemoveAll(c => c != null &&
                            (string.Equals(c.name, "DedeUserID__ckMd5", StringComparison.OrdinalIgnoreCase) ||
                             BilibiliAppFeedRules.IsInternalTokenCookie(c.name, c.domain)));
                    }
                    UpsertCookie(cookies, new BilibiliCookieEntry
                    {
                        name = "DedeUserID",
                        value = verifiedMidStr,
                        domain = ".bilibili.com",
                        path = "/",
                        secure = true,
                        expiresAtEpochSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 180L * 86400L
                    });
                    SavePersistedCookies();
                }
                Mid = mid;
                AuthVersion++;
                favoriteFolders.Clear();
                favFoldersLoaded = false;
                favFoldersAuthVersion = -1;
                viewCache.Clear();
                dashCache.Clear();
                regionRankCache.Clear();
                recommendRecentAids.Clear();
                recommendFreshIdx = 0;
                regionFeedDisplayId = 0;
                ResetAppRecommendBackoff();
            }
            IsVip = vip;
            SessionVerified = true;
            if (!string.IsNullOrEmpty(uname)) UserName = uname;
            else if (string.IsNullOrEmpty(UserName)) UserName = "UID " + mid;

            if (midChanged || vipChanged || nameChanged)
                AuthChanged?.Invoke();
        }

        static bool ParseIsVip(JObject navData)
        {
            if (navData == null) return false;
            var vipObj = navData["vip"] as JObject;
            int status = TryReadInt(navData["vipStatus"], out int vs) ? vs
                : (vipObj != null && TryReadInt(vipObj["status"], out int nestedVs) ? nestedVs : 0);
            return status == 1;
        }

        static string GenerateRandomDmBase64(int minLen, int maxLen)
        {
            int len;
            byte[] buf;
            lock (DmRand)
            {
                len = DmRand.Next(minLen, maxLen + 1);
                buf = new byte[len];
                for (int i = 0; i < len; i++)
                    buf[i] = (byte)DmAlphabet[DmRand.Next(DmAlphabet.Length)];
            }
            return Convert.ToBase64String(buf).TrimEnd('=');
        }

        string UpdateWbiKeysFromNavData(JObject data)
        {
            var wbiImg = data?["wbi_img"] as JObject;
            string imgKey = BilibiliWbiSigner.ExtractKeyFromUrl(TryReadString(wbiImg?["img_url"]));
            string subKey = BilibiliWbiSigner.ExtractKeyFromUrl(TryReadString(wbiImg?["sub_url"]));
            if (imgKey.Length >= 16 && subKey.Length >= 16)
            {
                wbiImgKey = imgKey;
                wbiSubKey = subKey;
                wbiFetchedAt = Time.unscaledTime;
                return BilibiliWbiSigner.ComputeMixinKey(imgKey, subKey);
            }
            return "";
        }

        static Dictionary<string, string> WithWebAntiRiskParams(Dictionary<string, string> queryParams)
        {
            var copy = queryParams != null
                ? new Dictionary<string, string>(queryParams, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            if (!copy.ContainsKey("dm_img_list")) copy["dm_img_list"] = DefaultDmImgList;
            if (!copy.ContainsKey("dm_img_str")) copy["dm_img_str"] = GenerateRandomDmBase64(16, 64);
            if (!copy.ContainsKey("dm_cover_img_str")) copy["dm_cover_img_str"] = GenerateRandomDmBase64(32, 128);
            if (!copy.ContainsKey("dm_img_inter")) copy["dm_img_inter"] = DefaultDmImgInter;
            return copy;
        }

        IEnumerator GetWbiJson(
            string wbiPath,
            string legacyPath,
            Dictionary<string, string> queryParams,
            Action<JObject, long> done,
            int timeoutSec = 10,
            string refererOverride = null,
            bool live = false)
        {
            yield return EnsureVisitorCookies();

            string mixinKey = "";
            yield return EnsureWbiMixinKey(forceRefresh: false, k => mixinKey = k);

            JObject result = null;
            long statusCode = 0;

            if (!string.IsNullOrEmpty(mixinKey))
            {
                var wbiParams = WithWebAntiRiskParams(queryParams);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    long wts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    string signedQuery = BilibiliWbiSigner.SignQuery(wbiParams, mixinKey, wts, out _);
                    string url = (live ? LiveApi : ApiOrigin) + wbiPath + (signedQuery.Length > 0 ? "?" + signedQuery : "");
                    yield return SendJsonGet(url, (j, c, _, __) => { result = j; statusCode = c; },
                        timeoutSec: timeoutSec, refererOverride: refererOverride);

                    int apiCode = TryReadInt(result?["code"], out int parsedApiCode) ? parsedApiCode : -1;
                    bool wbiRejected = statusCode == 403 || statusCode == 412 || apiCode == -403 || apiCode == -352;
                    if (result != null && apiCode == 0)
                    {
                        done?.Invoke(result, statusCode);
                        yield break;
                    }
                    if (wbiRejected && attempt == 0)
                    {
                        InvalidateWbiKeys();
                        mixinKey = "";
                        yield return EnsureWbiMixinKey(forceRefresh: true, k => mixinKey = k);
                        if (string.IsNullOrEmpty(mixinKey)) break;
                        continue;
                    }
                    break;
                }
            }

            if (!string.IsNullOrEmpty(legacyPath))
            {
                var sorted = new SortedDictionary<string, string>(queryParams ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                string query = BilibiliWbiSigner.BuildEncodedQuery(sorted, filterWbiChars: false);
                string fallbackUrl = ApiOrigin + legacyPath + (query.Length > 0 ? "?" + query : "");
                JObject fbJson = null;
                long fbCode = 0;
                yield return SendJsonGet(fallbackUrl, (j, c, _, __) => { fbJson = j; fbCode = c; },
                    timeoutSec: timeoutSec, refererOverride: refererOverride);
                if (fbJson != null && TryReadInt(fbJson["code"], out int fbApiCode) && fbApiCode == 0)
                {
                    done?.Invoke(fbJson, fbCode);
                    yield break;
                }
                if (result == null)
                {
                    result = fbJson;
                    statusCode = fbCode;
                }
            }

            done?.Invoke(result, statusCode);
        }

        public IEnumerator GetWbiBinary(
            string wbiPath,
            string legacyPath,
            Dictionary<string, string> queryParams,
            Action<byte[], long, string> done,
            int timeoutSec = 10)
        {
            yield return EnsureVisitorCookies();

            string mixinKey = "";
            yield return EnsureWbiMixinKey(forceRefresh: false, k => mixinKey = k);

            byte[] result = null;
            long statusCode = 0;
            string error = "";

            if (!string.IsNullOrEmpty(mixinKey))
            {
                var wbiParams = WithWebAntiRiskParams(queryParams);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    long wts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    string signedQuery = BilibiliWbiSigner.SignQuery(wbiParams, mixinKey, wts, out _);
                    string url = ApiOrigin + wbiPath + (signedQuery.Length > 0 ? "?" + signedQuery : "");
                    yield return SendBinaryGet(url, (b, c, e) => { result = b; statusCode = c; error = e; }, timeoutSec: timeoutSec);

                    bool jsonWbiError = false;
                    if (result != null && result.Length > 2 && result.Length < 512 && result[0] == (byte)'{')
                    {
                        try
                        {
                            var probe = JObject.Parse(Encoding.UTF8.GetString(result));
                            int apiCode = TryReadInt(probe["code"], out int probeCode) ? probeCode : 0;
                            if (apiCode == -403 || apiCode == -352) jsonWbiError = true;
                        }
                        catch { }
                    }

                    bool wbiRejected = statusCode == 403 || statusCode == 412 || jsonWbiError;
                    if (result != null && statusCode >= 200 && statusCode < 300 && !jsonWbiError)
                    {
                        done?.Invoke(result, statusCode, "");
                        yield break;
                    }
                    if (wbiRejected && attempt == 0)
                    {
                        InvalidateWbiKeys();
                        mixinKey = "";
                        yield return EnsureWbiMixinKey(forceRefresh: true, k => mixinKey = k);
                        if (string.IsNullOrEmpty(mixinKey)) break;
                        continue;
                    }
                    if (jsonWbiError)
                    {
                        result = null;
                        error = "wbi_rejected";
                    }
                    break;
                }
            }

            if (!string.IsNullOrEmpty(legacyPath))
            {
                var sorted = new SortedDictionary<string, string>(queryParams ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                string query = BilibiliWbiSigner.BuildEncodedQuery(sorted, filterWbiChars: false);
                string fallbackUrl = ApiOrigin + legacyPath + (query.Length > 0 ? "?" + query : "");
                byte[] fbBytes = null;
                long fbCode = 0;
                string fbErr = "";
                yield return SendBinaryGet(fallbackUrl, (b, c, e) => { fbBytes = b; fbCode = c; fbErr = e; }, timeoutSec: timeoutSec);
                if (fbBytes != null && fbCode >= 200 && fbCode < 300)
                {
                    done?.Invoke(fbBytes, fbCode, "");
                    yield break;
                }
                if (result == null)
                {
                    result = fbBytes;
                    statusCode = fbCode;
                    error = fbErr;
                }
            }

            done?.Invoke(result, statusCode, error);
        }

        // ---------------------------------------------------------------------
        // Link Normalization, Archive Parsing & 3D Metadata Helpers
        // ---------------------------------------------------------------------

        public static string ExtractBvid(string rawText)
        {
            var m = BvRe.Match(rawText ?? "");
            return m.Success ? m.Groups[1].Value : "";
        }

        public static bool TryExtractPgcId(string rawText, out long epId, out long seasonId)
        {
            epId = 0L;
            seasonId = 0L;
            string text = (rawText ?? "").Trim();
            if (text.Length == 0) return false;
            var ep = EpRe.Match(text);
            if (ep.Success && long.TryParse(ep.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedEp) && parsedEp > 0)
                epId = parsedEp;
            var ss = SsRe.Match(text);
            if (ss.Success && long.TryParse(ss.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSs) && parsedSs > 0)
                seasonId = parsedSs;
            return epId > 0 || seasonId > 0;
        }

        public static bool IsDirectVideoInput(string rawText)
        {
            string text = (rawText ?? "").Trim();
            if (text.Length == 0) return false;
            if (BvRe.IsMatch(text) || AvRe.IsMatch(text) || EpRe.IsMatch(text) || SsRe.IsMatch(text)) return true;
            string low = text.ToLowerInvariant();
            return low.Contains("bilibili.com/") || low.Contains("b23.tv/") || low.Contains("bili2233.cn/");
        }

        static bool NeedsShortUrlResolution(string text)
        {
            string low = (text ?? "").ToLowerInvariant();
            return (low.Contains("b23.tv/") || low.Contains("bili2233.cn/")) &&
                   !BvRe.IsMatch(text ?? "") &&
                   !EpRe.IsMatch(text ?? "") &&
                   !SsRe.IsMatch(text ?? "");
        }

        static string ExtractUrlOrSelf(string raw)
        {
            var m = UrlRe.Match(raw ?? "");
            if (m.Success) return m.Groups[1].Value.TrimEnd('.', ',', ';', '!', ')', '）', '】', ']', '>', '"', '\'');
            var bare = BareB23Re.Match(raw ?? "");
            if (bare.Success) return "https://" + bare.Groups[1].Value;
            return (raw ?? "").Trim();
        }

        static int ExtractExplicitPageNumber(string raw)
        {
            var m = PageQueryRe.Match(raw ?? "");
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p > 0)
                return p;
            return 0;
        }

        static int ExtractPageNumber(string raw)
        {
            int explicitPage = ExtractExplicitPageNumber(raw);
            return explicitPage > 0 ? explicitPage : 1;
        }

        IEnumerator ResolveShortUrl(string shortUrl, Action<string> done)
        {
            string current = shortUrl;
            if (!Uri.TryCreate(current, UriKind.Absolute, out _))
            {
                done?.Invoke(current);
                yield break;
            }

            if (current.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !IsPreviewMode)
                current = "https://" + current.Substring("http://".Length);

            if (!IsAllowedApiUrl(current))
            {
                done?.Invoke(shortUrl);
                yield break;
            }

#if UNITY_ANDROID && !UNITY_EDITOR
            string hopUrl = current;
            string lastAllowedBiliUrl = "";
            for (int hop = 0; hop < 3; hop++)
            {
                JObject wrapper = null;
                yield return RunAndroidBridgeHttpRequest(
                    "HEAD", hopUrl, "", "", "", binaryResponse: false, timeoutSec: 6, trackInteractiveAuth: false, w => wrapper = w);
                long status = TryReadLong(wrapper?["statusCode"], out long parsedStatus) ? parsedStatus : 0L;
                if (status < 300 || status >= 400)
                    break;
                string loc = ((string)wrapper?["location"] ?? "").Trim();
                if (string.IsNullOrEmpty(loc))
                    break;
                if (!Uri.TryCreate(hopUrl, UriKind.Absolute, out var baseUri) ||
                    !Uri.TryCreate(baseUri, loc, out var resolvedUri))
                    break;
                string nextUrl = resolvedUri.AbsoluteUri;
                if (!IsAllowedApiUrl(nextUrl))
                    break;
                if (LiveRoomId(nextUrl) > 0 || BvRe.IsMatch(nextUrl) || AvRe.IsMatch(nextUrl) || EpRe.IsMatch(nextUrl) || SsRe.IsMatch(nextUrl))
                {
                    done?.Invoke(nextUrl);
                    yield break;
                }
                if (nextUrl.IndexOf("bilibili.com", StringComparison.OrdinalIgnoreCase) >= 0)
                    lastAllowedBiliUrl = nextUrl;
                hopUrl = nextUrl;
            }
            done?.Invoke(!string.IsNullOrEmpty(lastAllowedBiliUrl) ? lastAllowedBiliUrl : shortUrl);
#else
            using var req = UnityWebRequest.Head(current);
            req.timeout = 6;
            req.SetRequestHeader("User-Agent", DefaultUserAgent);
            yield return req.SendWebRequest();
            string finalUrl = req.url;
            if (!string.IsNullOrEmpty(finalUrl) &&
                (finalUrl.IndexOf("bilibili.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 BvRe.IsMatch(finalUrl) || AvRe.IsMatch(finalUrl) || EpRe.IsMatch(finalUrl) || SsRe.IsMatch(finalUrl)))
            {
                done?.Invoke(finalUrl);
                yield break;
            }
            done?.Invoke(shortUrl);
#endif
        }

        public static bool IsPgcUri(string rawText) => TryExtractPgcId(rawText, out _, out _);

        public static string CleanAuthorDisplayName(string rawAuthor)
        {
            string s = (rawAuthor ?? "").Trim();
            int dot = s.IndexOf(" · ", StringComparison.Ordinal);
            if (dot > 0) s = s.Substring(0, dot).Trim();
            return s;
        }

        CatalogMedia ParseArchiveMedia(JObject row)
        {
            if (row == null) return null;
            string bvid = TryReadString(row["bvid"]).Trim();
            if (string.IsNullOrEmpty(bvid)) return null;
            var owner = row["owner"] as JObject ?? row["author"] as JObject;
            string title = StripHtmlTags(TryReadString(row["title"], bvid));
            string rawAuthor = owner != null ? TryReadString(owner["name"]) : "";
            if (string.IsNullOrWhiteSpace(rawAuthor))
                rawAuthor = TryReadString(row["author"]);
            string author = string.IsNullOrWhiteSpace(rawAuthor) ? "B站UP主" : rawAuthor.Trim();
            long authorMid = TryReadLong(owner?["mid"], out long ownerMid) ? ownerMid
                : (TryReadLong(row["mid"], out long rowMid) ? rowMid : 0L);
            string rawPic = TryReadString(row["pic"]);
            if (string.IsNullOrEmpty(rawPic)) rawPic = TryReadString(row["cover"]);
            string cover = NormalizeImageUrl(rawPic);
            string rawFace = TryReadString(owner?["face"]);
            string avatar = NormalizeImageUrl(!string.IsNullOrEmpty(rawFace) ? rawFace : rawPic);
            double dur = ParseDuration(row["duration"]);
            string desc = TryReadString(row["desc"]);
            if (string.IsNullOrEmpty(desc)) desc = TryReadString(row["description"]);
            string uri = TryReadString(row["uri"]).Trim();
            if (string.IsNullOrEmpty(uri) || !uri.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                uri = "https://www.bilibili.com/video/" + bvid;
            var stats = ParseArchiveStats(row["stat"] as JObject, row);
            return BuildCatalogMedia(bvid, uri, title, author, cover, avatar, dur, desc, authorMid, stats);
        }

        static long ReadStatCount(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return -1L;
            if (token.Type == JTokenType.Integer)
            {
                long v = token.Value<long>();
                return v >= 0L ? v : -1L;
            }
            if (token.Type == JTokenType.Float)
            {
                double d = token.Value<double>();
                return d >= 0d && !double.IsNaN(d) && !double.IsInfinity(d) ? (long)d : -1L;
            }
            return BilibiliStatsRules.TryParseCount(token.ToString(), out long parsed) ? parsed : -1L;
        }

        static BilibiliMediaStats ParseArchiveStats(JObject stat, JObject row = null)
        {
            long views = ReadStatCount(stat?["view"]);
            if (views < 0 && row != null) views = ReadStatCount(row["play"]);
            long danmaku = ReadStatCount(stat?["danmaku"]);
            if (danmaku < 0 && row != null) danmaku = ReadStatCount(row["video_review"]);
            long replies = ReadStatCount(stat?["reply"]);
            long likes = ReadStatCount(stat?["like"]);
            long coins = ReadStatCount(stat?["coin"]);
            if (coins < 0 && row != null) coins = ReadStatCount(row["coins"]);
            long favorites = ReadStatCount(stat?["favorite"]);
            long shares = ReadStatCount(stat?["share"]);
            long pubdate = 0L;
            if (row != null)
            {
                if (!TryReadLong(row["pubdate"], out pubdate) || pubdate <= 0L)
                    TryReadLong(row["ctime"], out pubdate);
                if (pubdate < 0L) pubdate = 0L;
            }
            var result = new BilibiliMediaStats
            {
                Views = views,
                Danmaku = danmaku,
                Replies = replies,
                Likes = likes,
                Coins = coins,
                Favorites = favorites,
                Shares = shares,
                PubDateUtc = pubdate
            };
            return result.HasAny ? result : null;
        }

        static CatalogMedia BuildCatalogMedia(
            string idFallback, string uri, string title, string author,
            string coverUrl, string avatarUrl, double durationSec, string description, long authorMid = 0L,
            BilibiliMediaStats stats = null)
        {
            string cleanTitle = string.IsNullOrWhiteSpace(title) ? idFallback : title.Trim();
            bool isNative3D = DetectNative3D(cleanTitle, description, out string stereoMode);
            string projection = DetectProjection(cleanTitle, description);
            return new CatalogMedia
            {
                Source = "bilibili",
                Uri = uri,
                Title = cleanTitle,
                BilibiliDescription = description,
                BilibiliStats = stats != null && stats.HasAny ? stats : null,
                Author = string.IsNullOrWhiteSpace(author) ? "B站UP主" : author.Trim(),
                AuthorMid = authorMid > 0 ? authorMid : 0L,
                Cover = NormalizeImageUrl(coverUrl),
                Avatar = NormalizeImageUrl(string.IsNullOrEmpty(avatarUrl) ? coverUrl : avatarUrl),
                Duration = (float)Math.Max(0d, durationSec),
                Native = isNative3D,
                Layout = NetworkManager.NormalizeStereo(isNative3D ? stereoMode : "mono"),
                Projection = projection
            };
        }

        static bool DetectNative3D(string title, string description, out string stereoMode)
        {
            string haystack = ((title ?? "") + " " + (description ?? "")).ToLowerInvariant();
            if (StereoAspect.HasLayoutTag(2, haystack)) { stereoMode = "ou"; return true; }
            for (int i = 0; i < Ou3DKeywords.Length; i++)
                if (haystack.Contains(Ou3DKeywords[i])) { stereoMode = "ou"; return true; }
            if (StereoAspect.HasLayoutTag(1, haystack)) { stereoMode = "sbs"; return true; }
            for (int i = 0; i < Sbs3DKeywords.Length; i++)
                if (haystack.Contains(Sbs3DKeywords[i])) { stereoMode = "sbs"; return true; }
            stereoMode = "mono";
            return false;
        }

        static string DetectProjection(string title, string description)
        {
            string haystack = ((title ?? "") + " " + (description ?? "")).ToLowerInvariant();
            for (int i = 0; i < Vr180Keywords.Length; i++)
                if (haystack.Contains(Vr180Keywords[i])) return "VR180";
            for (int i = 0; i < Vr360Keywords.Length; i++)
                if (haystack.Contains(Vr360Keywords[i])) return "VR360";
            return "flat";
        }

        static double ParseDuration(JToken raw)
        {
            if (raw == null || raw.Type == JTokenType.Null) return 0d;
            if (raw.Type == JTokenType.Integer || raw.Type == JTokenType.Float)
                return Math.Max(0d, raw.Value<double>());
            string s = raw.ToString().Trim();
            if (s.Length == 0) return 0d;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                return Math.Max(0d, sec);
            string[] parts = s.Split(':');
            if (parts.Length == 3 &&
                int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m) && int.TryParse(parts[2], out int sc))
                return Math.Max(0, h * 3600 + m * 60 + sc);
            if (parts.Length == 2 && int.TryParse(parts[0], out int m2) && int.TryParse(parts[1], out int s2))
                return Math.Max(0, m2 * 60 + s2);
            return 0d;
        }

        static string FormatProgressHint(long progressSec)
        {
            if (progressSec < 0) return "已看完";
            var span = TimeSpan.FromSeconds(progressSec);
            string formatted = span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");
            return "看到 " + formatted;
        }

        static string StripHtmlTags(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return WebUtility.HtmlDecode(HtmlTagRe.Replace(text, "")).Trim();
        }

        static Dictionary<string, string> ParseQueryString(string query, bool plusAsSpace = true)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return dict;
            string q = query.TrimStart('?');
            foreach (string pair in q.Split('&'))
            {
                if (string.IsNullOrEmpty(pair)) continue;
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string rawKey = pair.Substring(0, eq);
                string rawVal = pair.Substring(eq + 1);
                if (plusAsSpace)
                {
                    rawKey = rawKey.Replace('+', ' ');
                    rawVal = rawVal.Replace('+', ' ');
                }
                string k = Uri.UnescapeDataString(rawKey);
                string v = Uri.UnescapeDataString(rawVal);
                dict[k] = v;
            }
            return dict;
        }

        static string FormatNetworkError(long httpCode, string fallback) =>
            httpCode == 0 ? "无法连接 B站，请检查网络后重试"
            : httpCode == 412 ? "B站请求受限，请稍后重试或扫码登录"
            : fallback;
    }
}
