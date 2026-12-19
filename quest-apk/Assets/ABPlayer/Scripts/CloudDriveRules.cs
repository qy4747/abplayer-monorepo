using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace ABPlayer
{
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
    }
}
