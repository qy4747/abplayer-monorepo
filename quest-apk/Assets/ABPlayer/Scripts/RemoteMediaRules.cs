using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) constants, URL/auth validation,
    /// prefix matching, and merge helpers shared by cloud-drive and Emby flows.
    /// Compiled into both the Unity project and Tools/PlaybackRules.Tests.
    /// </summary>
    public static class RemoteMediaRules
    {
        public const string CloudDriveSourceId = "cloud_drive";
        public const string CloudDriveDisplayName = "网盘";
        public const string CloudDriveFolderGroup = "cloud_folder";
        public const string CloudDriveRecentTab = "cloud_recent";

        public const string EmbySourceId = "emby";
        public const string EmbyDisplayName = "Emby";

        public const string KindWebDav = "webdav";
        public const string KindOpenList = "openlist";
        public const string Kind115Open = "115_open";

        public const string KindEmby = "emby";
        public const string KindJellyfin = "jellyfin";

        public const string AuthNone = "none";
        public const string AuthBasic = "basic";
        public const string AuthPassword = "password";
        public const string AuthToken = "token";
        public const string AuthPkce = "pkce";
        public const string AuthApiKey = "api_key";

        public const int MaxEntriesPerKind = 16;
        public const int MaxPairingPayloadBytes = 65536;
        public const int MaxIdLength = 64;
        public const int MaxNameLength = 64;
        public const int MaxUrlLength = 512;
        public const int MaxPathLength = 512;
        public const int MaxIdentityLength = 128;
        public const int MaxSecretLength = 4096;

        public const double AutoReResolveCooldownSeconds = 60d;
        public const int AutoReResolveMaxAttempts = 3;
        public const double AutoReResolveResetSeconds = 600d;

        static readonly HashSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".ts", ".m2ts", ".mts",
            ".flv", ".wmv", ".mpg", ".mpeg", ".3gp", ".3g2", ".m3u8", ".mpd", ".rmvb"
        };

        static readonly HashSet<string> SubtitleExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".srt", ".ass", ".ssa", ".vtt", ".sub", ".sup", ".ttml", ".dfxp"
        };

        static readonly HashSet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp"
        };

        static readonly Regex Vr180Re = new Regex(@"(^|[\s._\-\[\(\+])(vr180|180x180|180)($|[\s._\-\]\)\+])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Vr360Re = new Regex(@"(^|[\s._\-\[\(\+])(vr360|360x180|360)($|[\s._\-\]\)\+])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SbsRe = new Regex(@"(^|[\s._\-\[\(\+])(sbs|hsbs|half[\-_]?sbs|fsbs|full[\-_]?sbs|lr|rl|3dh)($|[\s._\-\]\)\+])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex TbRe = new Regex(@"(^|[\s._\-\[\(\+])(ou|hou|half[\-_]?ou|tb|htb|tab|bt|3dv)($|[\s._\-\]\)\+])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsRemoteMediaSource(string source) =>
            string.Equals(source, CloudDriveSourceId, StringComparison.Ordinal) ||
            string.Equals(source, EmbySourceId, StringComparison.Ordinal);

        public static bool IsSensitiveAuthHeader(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string trimmed = name.Trim();
            return trimmed.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-Access-Token", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-MediaBrowser-Token", StringComparison.OrdinalIgnoreCase);
        }

        public static bool HasControlOrFormat(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                    return true;
            }
            return false;
        }

        public static bool IsValidOptionalField(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return true;
            return value.Length <= maxLength && !HasControlOrFormat(value);
        }

        public static bool IsValidRequiredField(string value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            return value.Length <= maxLength && !HasControlOrFormat(value);
        }

        public static string NormalizeCloudKind(string kind) =>
            (kind ?? "").Trim().ToLowerInvariant();

        public static string NormalizeEmbyKind(string kind)
        {
            string k = (kind ?? "").Trim().ToLowerInvariant();
            return k == KindJellyfin ? KindJellyfin : (k == KindEmby ? KindEmby : "");
        }

        public static string NormalizeAuthMode(string authMode) =>
            (authMode ?? "").Trim().ToLowerInvariant();

        public static bool IsAllowedCloudAuth(string kind, string authMode)
        {
            string k = NormalizeCloudKind(kind);
            string m = NormalizeAuthMode(authMode);
            if (k == KindWebDav) return m == AuthBasic || m == AuthNone;
            if (k == KindOpenList) return m == AuthPassword || m == AuthToken || m == AuthNone;
            if (k == Kind115Open) return m == AuthPkce;
            return false;
        }

        public static bool IsAllowedEmbyAuth(string kind, string authMode)
        {
            string k = NormalizeEmbyKind(kind);
            if (k.Length == 0) return false;
            string m = NormalizeAuthMode(authMode);
            return m == AuthApiKey || m == AuthPassword || m == AuthToken;
        }

        /// <summary>
        /// Normalizes an http(s) base URL allowing optional subpaths (e.g. /emby, /dav/media),
        /// while rejecting userinfo, backslashes, traversal segments, query, fragment, and control chars.
        /// </summary>
        public static bool TryNormalizeBaseUrl(string raw, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.Length == 0 || s.Length > MaxUrlLength) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '@' || c == '\\' ||
                    char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                    return false;
            }
            if (!s.Contains("://")) s = "http://" + s;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            if (uri.Host.Length == 0 || uri.Port <= 0 || uri.Port > 65535) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
            if (uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;

            string rawPath = ExtractRawPath(s);
            string cleanPath = NormalizeUrlPath(rawPath, out bool pathOk);
            if (!pathOk) return false;

            string scheme = uri.Scheme.ToLowerInvariant();
            string host = uri.Host.ToLowerInvariant();
            if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith("[", StringComparison.Ordinal))
                host = "[" + host + "]";
            bool isDefaultPort = (scheme == "http" && uri.Port == 80) || (scheme == "https" && uri.Port == 443);
            string authority = isDefaultPort ? host : host + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
            normalized = scheme + "://" + authority + cleanPath;
            return normalized.Length <= MaxUrlLength;
        }

        static string ExtractRawPath(string absoluteUrl)
        {
            int schemeEnd = absoluteUrl.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0) return "";
            int pathStart = absoluteUrl.IndexOf('/', schemeEnd + 3);
            if (pathStart < 0) return "";
            return absoluteUrl.Substring(pathStart);
        }

        static string NormalizeUrlPath(string rawPath, out bool ok)
        {
            ok = false;
            if (string.IsNullOrEmpty(rawPath) || rawPath == "/")
            {
                ok = true;
                return "";
            }
            string[] parts = rawPath.Split('/');
            var kept = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string seg = parts[i];
                if (seg.Length == 0) continue;
                string decoded;
                try { decoded = Uri.UnescapeDataString(seg); }
                catch (UriFormatException) { return ""; }
                if (decoded == "." || decoded == ".." || decoded.IndexOf('\\') >= 0 ||
                    decoded.IndexOf('/') >= 0 || HasControlOrFormat(decoded))
                    return "";
                kept.Add(seg);
            }
            ok = true;
            return kept.Count == 0 ? "" : "/" + string.Join("/", kept);
        }

        /// <summary>
        /// Checks whether targetUrl shares the exact origin (scheme, host, port) and normalized
        /// path prefix of baseUrl with a strict '/' segment boundary (/emby does not match /emby2).
        /// </summary>
        public static bool MatchesBaseUrlPrefix(string baseUrl, string targetUrl)
        {
            if (!TryNormalizeBaseUrl(baseUrl, out string normBase)) return false;
            if (string.IsNullOrWhiteSpace(targetUrl) || targetUrl.IndexOf('\\') >= 0 || HasControlOrFormat(targetUrl))
                return false;
            if (!Uri.TryCreate(normBase, UriKind.Absolute, out var baseUri) ||
                !Uri.TryCreate(targetUrl.Trim(), UriKind.Absolute, out var targetUri))
                return false;
            if (!string.IsNullOrEmpty(targetUri.UserInfo)) return false;
            if (!string.Equals(baseUri.Scheme, targetUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(baseUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase) ||
                baseUri.Port != targetUri.Port)
                return false;

            string basePath = baseUri.AbsolutePath.TrimEnd('/');
            string targetPath = targetUri.AbsolutePath;
            if (string.IsNullOrEmpty(basePath)) return true;
            if (string.Equals(targetPath, basePath, StringComparison.Ordinal)) return true;
            return targetPath.StartsWith(basePath + "/", StringComparison.Ordinal);
        }

        public static T SelectBestPrefixMatch<T>(
            IReadOnlyList<T> items,
            Func<T, string> getId,
            Func<T, string> getBaseUrl,
            string activeId,
            string targetUrl) where T : class
        {
            if (items == null || items.Count == 0 || string.IsNullOrWhiteSpace(targetUrl)) return null;
            T best = null;
            int bestLen = -1;
            bool bestIsActive = false;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null) continue;
                string url = getBaseUrl(item);
                if (!TryNormalizeBaseUrl(url, out string norm)) continue;
                if (!MatchesBaseUrlPrefix(norm, targetUrl)) continue;
                bool isActive = !string.IsNullOrEmpty(activeId) &&
                    string.Equals(getId(item), activeId, StringComparison.Ordinal);
                int len = norm.Length;
                if (len > bestLen || (len == bestLen && isActive && !bestIsActive))
                {
                    best = item;
                    bestLen = len;
                    bestIsActive = isActive;
                }
            }
            return best;
        }

        public static string BuildCloudItemUri(string driveId, string itemId) =>
            "cloud:" + Uri.EscapeDataString((driveId ?? "").Trim()) + ":" + Uri.EscapeDataString((itemId ?? "").Trim());

        public static bool TryParseCloudItemUri(string uri, out string driveId, out string itemId)
        {
            driveId = "";
            itemId = "";
            if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("cloud:", StringComparison.Ordinal)) return false;
            string rest = uri.Substring(6);
            int sep = rest.IndexOf(':');
            if (sep <= 0 || sep >= rest.Length - 1) return false;
            try
            {
                driveId = Uri.UnescapeDataString(rest.Substring(0, sep));
                itemId = Uri.UnescapeDataString(rest.Substring(sep + 1));
            }
            catch (UriFormatException) { return false; }
            return !string.IsNullOrEmpty(driveId) && !string.IsNullOrEmpty(itemId);
        }

        public static string BuildEmbyItemUri(string serverId, string itemId) =>
            "emby:" + Uri.EscapeDataString((serverId ?? "").Trim()) + ":" + Uri.EscapeDataString((itemId ?? "").Trim());

        public static bool TryParseEmbyItemUri(string uri, out string serverId, out string itemId)
        {
            serverId = "";
            itemId = "";
            if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("emby:", StringComparison.Ordinal)) return false;
            string rest = uri.Substring(5);
            int sep = rest.IndexOf(':');
            if (sep <= 0 || sep >= rest.Length - 1) return false;
            try
            {
                serverId = Uri.UnescapeDataString(rest.Substring(0, sep));
                itemId = Uri.UnescapeDataString(rest.Substring(sep + 1));
            }
            catch (UriFormatException) { return false; }
            return !string.IsNullOrEmpty(serverId) && !string.IsNullOrEmpty(itemId);
        }

        public static bool ShouldPreserveSecret(
            string oldKind, string oldBaseUrl, string oldAuthMode,
            string newKind, string newBaseUrl, string newAuthMode,
            string incomingSecret)
        {
            if (!string.IsNullOrEmpty(incomingSecret)) return false;
            if (!string.Equals(oldKind ?? "", newKind ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(oldAuthMode ?? "", newAuthMode ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            return string.Equals((oldBaseUrl ?? "").TrimEnd('/'), (newBaseUrl ?? "").TrimEnd('/'), StringComparison.Ordinal);
        }

        public static List<T> UpsertById<T>(
            IReadOnlyList<T> existing,
            IEnumerable<T> incoming,
            Func<T, string> getId,
            Func<T, T, T> merge,
            int maxCount = MaxEntriesPerKind)
        {
            var result = new List<T>();
            var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
            if (existing != null)
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    var item = existing[i];
                    if (item == null) continue;
                    string id = (getId(item) ?? "").Trim();
                    if (id.Length == 0 || indexById.ContainsKey(id)) continue;
                    indexById[id] = result.Count;
                    result.Add(item);
                }
            }
            if (incoming != null)
            {
                foreach (var inc in incoming)
                {
                    if (inc == null) continue;
                    string id = (getId(inc) ?? "").Trim();
                    if (id.Length == 0) continue;
                    if (indexById.TryGetValue(id, out int idx))
                    {
                        result[idx] = merge(result[idx], inc);
                    }
                    else if (result.Count < maxCount)
                    {
                        indexById[id] = result.Count;
                        result.Add(merge(default(T), inc));
                    }
                }
            }
            return result;
        }

        public static bool FitsPairingPayloadLimit(string json)
        {
            if (json == null) return false;
            if (json.Length > MaxPairingPayloadBytes) return false;
            return Encoding.UTF8.GetByteCount(json) <= MaxPairingPayloadBytes;
        }

        public static string FormatConsentSummary(string label, IReadOnlyList<string> items, int maxShown = 3)
        {
            if (items == null || items.Count == 0) return "";
            int shown = Math.Min(Math.Max(1, maxShown), items.Count);
            var sb = new StringBuilder();
            sb.Append(label).Append('：');
            for (int i = 0; i < shown; i++)
            {
                if (i > 0) sb.Append("、");
                sb.Append(items[i]);
            }
            if (items.Count > shown)
                sb.Append(" 等共 ").Append(items.Count).Append(" 项");
            return sb.ToString();
        }

        public static bool IsVideoFilename(string name)
        {
            string ext = ExtractExtension(name);
            return ext.Length > 0 && VideoExtensions.Contains(ext);
        }

        public static bool IsSubtitleFilename(string name)
        {
            string ext = ExtractExtension(name);
            return ext.Length > 0 && SubtitleExtensions.Contains(ext);
        }

        public static bool IsImageFilename(string name)
        {
            string ext = ExtractExtension(name);
            return ext.Length > 0 && ImageExtensions.Contains(ext);
        }

        public static string ExtractExtension(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            int slash = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
            int dot = name.LastIndexOf('.');
            if (dot <= slash || dot >= name.Length - 1) return "";
            return name.Substring(dot);
        }

        public static bool TryDetectVrAndStereoFromFilename(string name, out string projection, out string layout)
        {
            projection = "flat";
            layout = "mono";
            if (string.IsNullOrWhiteSpace(name)) return false;
            bool is360 = Vr360Re.IsMatch(name);
            bool is180 = !is360 && Vr180Re.IsMatch(name);
            if (is360) projection = "VR360";
            else if (is180) projection = "VR180";

            bool isTb = TbRe.IsMatch(name);
            bool isSbs = !isTb && SbsRe.IsMatch(name);
            if (isTb) layout = "tb";
            else if (isSbs) layout = "sbs";
            else if (is180) layout = "sbs";

            return is360 || is180 || isTb || isSbs;
        }

        public static double SanitizeResumeSeconds(double seconds, double duration)
        {
            if (!double.IsFinite(seconds) || seconds <= 0.5d) return 0d;
            if (duration > 0d && seconds >= duration - Math.Min(2d, duration * 0.1d)) return 0d;
            return seconds;
        }

        public static bool CanAutoReResolve(
            int attemptCount,
            double secondsSinceLastAttempt,
            double sustainedPlaySeconds,
            out bool shouldResetCount)
        {
            shouldResetCount = sustainedPlaySeconds >= AutoReResolveResetSeconds;
            int effectiveAttempts = shouldResetCount ? 0 : Math.Max(0, attemptCount);
            if (effectiveAttempts >= AutoReResolveMaxAttempts) return false;
            if (attemptCount > 0 && !shouldResetCount && secondsSinceLastAttempt < AutoReResolveCooldownSeconds)
                return false;
            return true;
        }
    }
}
