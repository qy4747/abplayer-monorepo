using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ABPlayer
{
    internal enum CloudSort { NameAscending, NameDescending, Newest, Oldest, Provider }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) helpers for WebDAV/OpenList/115 Open Platform.
    /// </summary>
    public static class CloudDriveRules
    {
        public const string Open115UserAgent = "ABPlayer/1.2 (Android; Quest)";
        public const string Open115AuthBase = "https://passportapi.115.com";
        public const string Open115QrStatusBase = "https://qrcodeapi.115.com";
        public const string Open115ApiBase = "https://proapi.115.com";
        public const int Open115MaxQrBytes = 230;
        public const string Open115DefaultClientIdResource = "CloudDrive115ClientId";

        internal const int PageSize = 100;
        internal const int RequestSize = 500;
        internal const int MaxDirectoryEntries = 5000;

        internal static string SortQuery115(CloudSort sort)
        {
            if (sort == CloudSort.Provider) return "";
            string key = sort == CloudSort.Newest || sort == CloudSort.Oldest ? "user_utime" : "file_name";
            int asc = sort == CloudSort.NameAscending || sort == CloudSort.Oldest ? 1 : 0;
            return $"&o={key}&asc={asc}";
        }

        // Unknown or placeholder timestamps sort last in either direction.
        internal static long ModifiedUtcMs(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0;
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long epoch))
            {
                if (epoch <= 0 || epoch > 253402300799999L) return 0;
                return epoch < 100000000000L ? epoch * 1000 : epoch;
            }
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) return 0;
            return Math.Max(0, date.ToUnixTimeMilliseconds());
        }

        internal static List<T> OrderDirectory<T>(IEnumerable<T> items, CloudSort sort,
            Func<T, bool> folder, Func<T, string> title, Func<T, string> id, IReadOnlyDictionary<string, long> modified)
        {
            var byName = Comparer<string>.Create((a, b) => LoungeRules.Natural(a ?? "", b ?? ""));
            var ordered = items.OrderByDescending(folder);
            if (sort == CloudSort.Newest || sort == CloudSort.Oldest)
            {
                ordered = ordered.ThenBy(item =>
                {
                    if (!modified.TryGetValue(id(item), out long time) || time <= 0) return long.MaxValue;
                    return sort == CloudSort.Newest ? -time : time;
                });
            }
            ordered = sort == CloudSort.NameDescending ? ordered.ThenByDescending(title, byName) : ordered.ThenBy(title, byName);
            return ordered.ThenBy(id, StringComparer.Ordinal).ToList();
        }

        internal static (int Page, int Start, int Count, bool HasNext) PageRange(int total, int page)
        {
            total = Math.Max(0, total);
            page = Math.Max(1, Math.Min(page, 1 + (total - 1) / PageSize));
            int start = (page - 1) * PageSize;
            int count = Math.Min(total - start, PageSize);
            return (page, start, count, start + count < total);
        }

        // Offset counts raw remote rows, including non-media. Continue until an empty page if
        // the provider supplies no count and silently clamps the requested page size.
        internal static (bool Continue, bool Incomplete) NextBatch(int request, int offset, int received, int added,
            int? total, bool? hasMore)
        {
            bool next = hasMore ?? (total.HasValue ? offset < total.Value : received > 0);
            bool blocked = next && (added == 0 || offset >= MaxDirectoryEntries || request >= MaxDirectoryEntries / PageSize);
            bool inconsistent = total.HasValue && (offset > total.Value || next != (offset < total.Value));
            return (next && !blocked, blocked || inconsistent || added != received);
        }

        public static string NormalizePath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return "/";
            string s = rawPath.Trim().Replace('\\', '/');
            string[] parts = s.Split('/');
            var kept = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string seg = parts[i];
                if (seg.Length == 0 || seg == ".") continue;
                if (seg == "..")
                {
                    if (kept.Count > 0) kept.RemoveAt(kept.Count - 1);
                    continue;
                }
                if (RemoteMediaRules.HasControlOrFormat(seg)) continue;
                kept.Add(seg);
            }
            return kept.Count == 0 ? "/" : "/" + string.Join("/", kept);
        }

        public static string JoinPath(string parent, string child)
        {
            string p = NormalizePath(parent);
            if (string.IsNullOrWhiteSpace(child)) return p;
            string c = child.Trim().TrimStart('/');
            if (c.Length == 0) return p;
            return NormalizePath(p == "/" ? "/" + c : p + "/" + c);
        }

        public static string ParentPath(string path)
        {
            string p = NormalizePath(path);
            if (p == "/") return "/";
            int idx = p.LastIndexOf('/');
            return idx <= 0 ? "/" : p.Substring(0, idx);
        }

        public static void GeneratePkcePair(out string verifier, out string challenge)
        {
            byte[] raw = new byte[48];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(raw);
            verifier = Base64UrlEncode(raw);
            challenge = ComputePkceChallenge(verifier);
        }

        public static string ComputePkceChallenge(string verifier)
        {
            if (string.IsNullOrEmpty(verifier)) return "";
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.ASCII.GetBytes(verifier));
            return Base64UrlEncode(hash);
        }

        public static string Base64UrlEncode(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            return Convert.ToBase64String(bytes)
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=');
        }

        public static int ComputeBackoffSeconds(int attempt, int retryAfterSeconds = 0)
        {
            int clampedAttempt = Math.Max(0, Math.Min(attempt, 5));
            int exp = Math.Min(30, 1 << clampedAttempt);
            if (retryAfterSeconds > 0)
                return Math.Min(60, Math.Max(exp, retryAfterSeconds));
            return exp;
        }

        public static bool FitsQrCodeLimit(string content)
        {
            if (string.IsNullOrEmpty(content)) return false;
            return Encoding.UTF8.GetByteCount(content) <= Open115MaxQrBytes;
        }

        public static bool IsTokenAuthMode(string kind, string authMode)
        {
            string k = RemoteMediaRules.NormalizeCloudKind(kind);
            if (k == RemoteMediaRules.Kind115Open) return true;
            if (k == RemoteMediaRules.KindOpenList)
            {
                string m = RemoteMediaRules.NormalizeAuthMode(authMode);
                return m == RemoteMediaRules.AuthPassword || m == RemoteMediaRules.AuthToken;
            }
            return false;
        }

        public static string BuildBasicAuthHeader(string username, string password)
        {
            string raw = (username ?? "") + ":" + (password ?? "");
            return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
        }

        public static string BuildOpenListDownloadUrl(string baseUrl, string rawPath, string sign)
        {
            if (!RemoteMediaRules.TryNormalizeBaseUrl(baseUrl, out string normBase)) return "";
            string normPath = NormalizePath(rawPath);
            string[] segs = normPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder(normBase).Append("/d");
            for (int i = 0; i < segs.Length; i++)
                sb.Append('/').Append(Uri.EscapeDataString(segs[i]));
            if (!string.IsNullOrWhiteSpace(sign))
                sb.Append("?sign=").Append(Uri.EscapeDataString(sign.Trim()));
            return sb.ToString();
        }

        // Match names from this directory only. No speculative requests for other extensions.
        internal static bool TryFindPoster<T>(Dictionary<string, T> images, string filename, out T poster)
        {
            poster = default;
            if (images.Count == 0 || string.IsNullOrEmpty(filename)) return false;
            string stem = System.IO.Path.GetFileNameWithoutExtension(filename);
            if (images.TryGetValue(stem, out poster)) return true;
            return RemoteMediaRules.IsVideoFilename(filename) &&
                (images.TryGetValue(stem + "-poster", out poster) ||
                 images.TryGetValue(stem + ".poster", out poster) ||
                 images.TryGetValue(stem + "-cover", out poster) ||
                 images.TryGetValue(stem + "-thumb", out poster) ||
                 images.TryGetValue(filename, out poster));
        }

        internal static string ThumbnailUrl(string raw, string baseUrl = "")
        {
            string value = (raw ?? "").Trim();
            if (value.Length == 0 || value.Contains('\\') || RemoteMediaRules.HasControlOrFormat(value)) return "";
            if (value.StartsWith("//", StringComparison.Ordinal))
                value = (Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin) ? origin.Scheme : "https") + ":" + value;
            else if (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                     !value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                if (!RemoteMediaRules.TryNormalizeBaseUrl(baseUrl, out string norm) ||
                    value.IndexOf(':') >= 0 || value.StartsWith("?", StringComparison.Ordinal)) return "";
                string prefix = new Uri(norm).AbsolutePath.TrimEnd('/') + "/";
                value = value.StartsWith(prefix, StringComparison.Ordinal)
                    ? new Uri(norm).GetLeftPart(UriPartial.Authority) + value
                    : norm + "/" + value.TrimStart('/');
                if (!RemoteMediaRules.MatchesBaseUrlPrefix(norm, value)) return "";
            }
            return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
                (uri.Scheme == "http" || uri.Scheme == "https") && uri.UserInfo.Length == 0 && uri.Host.Length > 0
                ? uri.AbsoluteUri : "";
        }
    }
}
