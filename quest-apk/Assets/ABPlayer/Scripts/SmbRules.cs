using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    public enum SmbSortMode
    {
        NameAsc = 0,
        NameDesc = 1,
        Newest = 2,
        Oldest = 3,
        SizeDesc = 4
    }

    public sealed class SmbDirectoryItem
    {
        public string Name = "";
        public string RelativePath = "";
        public bool IsDirectory;
        public bool IsShare;
        public long SizeBytes;
        public long ModifiedUtcMs;
        public string Remark = "";
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1 / C# 9.0) rules for native SMB2/SMB3 LAN video sources:
    /// strict URI/host/share/path validation and anti-traversal defense, credential rules,
    /// sensitive log redaction, NTSTATUS reconnect/backoff classification, and directory sorting/paging.
    /// Compiled into both the Unity project and Tools/PlaybackRules.Tests.
    /// </summary>
    public static class SmbRules
    {
        public const string SourceId = "smb";
        public const string Tab = "smb";
        public const string DisplayName = "局域网 SMB";
        public const string FolderGroup = "smb_folder";

        public const int DefaultPort = 445;
        public const string HeaderServerId = "X-ABPlayer-Smb-Server-Id";

        public const string AuthGuest = "guest";
        public const string AuthPassword = "password";

        public const int MaxServers = 16;
        public const int MaxRecentItems = 50;
        public const int DefaultPageSize = 100;
        public const int MaxBrowseEntries = 2000;
        public const int MaxIdLength = 64;
        public const int MaxNameLength = 64;
        public const int MaxHostLength = 253;
        public const int MaxShareLength = 128;
        public const int MaxPathLength = 1024;
        public const int MaxPathDepth = 32;
        public const int MaxDomainLength = 128;
        public const int MaxIdentityLength = 128;
        public const int MaxSecretLength = 1024;

        public const int MaxReconnectAttempts = 3;
        public const int InitialReconnectDelayMs = 250;
        public const int MaxReconnectDelayMs = 4000;
        public const int DefaultConnectTimeoutMs = 8000;
        public const int DefaultReadTimeoutMs = 15000;
        public const int IdlePoolTtlMs = 45000;

        // Well-known SMB2/NTSTATUS codes used for reconnect vs permanent-failure classification.
        public const uint StatusSuccess = 0x00000000u;
        public const uint StatusPending = 0x00000103u;
        public const uint StatusNoMoreFiles = 0x80000006u;
        public const uint StatusEndOfFile = 0xC0000011u;
        public const uint StatusMoreProcessingRequired = 0xC0000016u;
        public const uint StatusAccessDenied = 0xC0000022u;
        public const uint StatusObjectNameNotFound = 0xC0000034u;
        public const uint StatusObjectPathNotFound = 0xC000003Au;
        public const uint StatusLogonFailure = 0xC000006Du;
        public const uint StatusPasswordExpired = 0xC0000071u;
        public const uint StatusAccountDisabled = 0xC0000072u;
        public const uint StatusInsufficientResources = 0xC000009Au;
        public const uint StatusIoTimeout = 0xC00000B5u;
        public const uint StatusBadNetworkName = 0xC00000CCu;
        public const uint StatusNetworkNameDeleted = 0xC00000C9u;
        public const uint StatusFileClosed = 0xC0000128u;
        public const uint StatusUserSessionDeleted = 0xC0000203u;
        public const uint StatusConnectionReset = 0xC000020Du;
        public const uint StatusAccountLockedOut = 0xC0000234u;
        public const uint StatusConnectionDisconnected = 0xC000020Cu;
        public const uint StatusNetworkSessionExpired = 0xC000035Cu;

        static readonly HashSet<string> HiddenSystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".", "..", "#recycle", "@eaDir", "$RECYCLE.BIN",
            "System Volume Information", ".DS_Store", "Thumbs.db",
            "@SynoResource", "@SynoEAStream", ".Spotlight-V100", ".Trashes"
        };

        static readonly Regex UriUserInfoRe = new Regex(
            @"\b(smb|https?|ftp)://([^\s/@]+)@",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static readonly Regex KeyValueSecretRe = new Regex(
            @"(?i)(\""?(?:password|passwd|pwd|secret|ntlm|ntHash|sessionKey|signingKey|encryptionKey|decryptionKey|authorization|access_token|token)\""?\s*[:=]\s*)(\""[^\""]*\""|'[^']*'|[^\s,;&\}]+)",
            RegexOptions.Compiled);

        public static bool HasControlOrFormat(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\0' || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                    return true;
            }
            return false;
        }

        public static bool IsValidRequiredField(string value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            return value.Length <= maxLength && !HasControlOrFormat(value);
        }

        public static bool IsValidOptionalField(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return true;
            return value.Length <= maxLength && !HasControlOrFormat(value);
        }

        public static string NormalizeAuthMode(string authMode)
        {
            string m = (authMode ?? "").Trim().ToLowerInvariant();
            if (m.Length == 0 || m == "anonymous") return AuthGuest;
            return m;
        }

        public static bool IsAllowedAuthMode(string authMode)
        {
            string m = NormalizeAuthMode(authMode);
            return m == AuthGuest || m == AuthPassword;
        }

        public static bool TryNormalizePort(int port, out int normalized)
        {
            if (port == 0)
            {
                normalized = DefaultPort;
                return true;
            }
            if (port > 0 && port <= 65535)
            {
                normalized = port;
                return true;
            }
            normalized = 0;
            return false;
        }

        public static bool TryNormalizeHost(string raw, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.Length == 0 || s.Length > MaxHostLength) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c) || c == '\0' || char.IsControl(c) ||
                    char.GetUnicodeCategory(c) == UnicodeCategory.Format ||
                    c == '@' || c == '/' || c == '\\' || c == '?' || c == '#' || c == '%')
                    return false;
            }

            if (s.StartsWith("[", StringComparison.Ordinal) || s.EndsWith("]", StringComparison.Ordinal))
            {
                if (!s.StartsWith("[", StringComparison.Ordinal) || !s.EndsWith("]", StringComparison.Ordinal) || s.Length <= 2)
                    return false;
                string inner = s.Substring(1, s.Length - 2);
                if (!IPAddress.TryParse(inner, out var ip6) || ip6.AddressFamily != AddressFamily.InterNetworkV6)
                    return false;
                normalized = ip6.ToString().ToLowerInvariant();
                return normalized.Length <= MaxHostLength;
            }

            if (s.IndexOf(':') >= 0)
            {
                if (!IPAddress.TryParse(s, out var rawIp6) || rawIp6.AddressFamily != AddressFamily.InterNetworkV6)
                    return false;
                normalized = rawIp6.ToString().ToLowerInvariant();
                return normalized.Length <= MaxHostLength;
            }

            if (IPAddress.TryParse(s, out var ip4) && ip4.AddressFamily == AddressFamily.InterNetwork)
            {
                // Reject abbreviated forms like "127.1" that might confuse parsers.
                string canonical4 = ip4.ToString();
                if (!string.Equals(s, canonical4, StringComparison.Ordinal))
                    return false;
                normalized = canonical4;
                return true;
            }

            // Hostname / NetBIOS / mDNS label validation (no empty labels, no "..", no leading/trailing hyphen).
            string lower = s.TrimEnd('.').ToLowerInvariant();
            if (lower.Length == 0 || lower.Length > MaxHostLength) return false;
            string[] labels = lower.Split('.');
            for (int i = 0; i < labels.Length; i++)
            {
                string label = labels[i];
                if (label.Length == 0 || label.Length > 63) return false;
                if (label[0] == '-' || label[label.Length - 1] == '-') return false;
                for (int j = 0; j < label.Length; j++)
                {
                    char c = label[j];
                    bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
                    if (!ok) return false;
                }
            }
            normalized = lower;
            return true;
        }

        public static bool IsHiddenOrAdminShare(string shareName)
        {
            if (string.IsNullOrWhiteSpace(shareName)) return true;
            string trimmed = shareName.Trim();
            return trimmed.EndsWith("$", StringComparison.Ordinal);
        }

        public static bool TryNormalizeShareName(string raw, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.Length == 0 || s.Length > MaxShareLength || HasControlOrFormat(s)) return false;
            if (!IsSafeSingleSegment(s)) return false;
            normalized = s;
            return true;
        }

        public static bool IsSafeSingleSegment(string segment)
        {
            if (string.IsNullOrEmpty(segment) || HasControlOrFormat(segment)) return false;
            if (segment == "." || segment == "..") return false;
            if (segment.IndexOf('/') >= 0 || segment.IndexOf('\\') >= 0) return false;
            if (HasIllegalWindowsNameChar(segment)) return false;

            // Check percent-decoded forms to catch %2e%2e, %252e%252e, %2f, %5c, %00,
            // while allowing literal '%' in already-decoded filenames (e.g. "100%.mp4").
            string cur = segment;
            for (int pass = 0; pass < 2; pass++)
            {
                if (!ContainsHexPercentEscape(cur)) break;
                string decoded;
                try { decoded = Uri.UnescapeDataString(cur); }
                catch (UriFormatException) { return false; }
                if (string.Equals(decoded, cur, StringComparison.Ordinal)) break;
                if (HasControlOrFormat(decoded)) return false;
                if (decoded == "." || decoded == ".." ||
                    decoded.IndexOf('/') >= 0 || decoded.IndexOf('\\') >= 0 ||
                    HasIllegalWindowsNameChar(decoded))
                    return false;
                cur = decoded;
            }
            return true;
        }

        static bool ContainsHexPercentEscape(string s)
        {
            for (int i = 0; i + 2 < s.Length; i++)
            {
                if (s[i] == '%' && IsHexDigit(s[i + 1]) && IsHexDigit(s[i + 2]))
                    return true;
            }
            return false;
        }

        static bool IsHexDigit(char c) =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

        public static string FormatHostForAddress(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host)) return "";
            string clean = host.Trim();
            bool isIpv6 = clean.IndexOf(':') >= 0 && !clean.StartsWith("[", StringComparison.Ordinal);
            if (port > 0 && port != DefaultPort)
                return isIpv6 ? $"[{clean}]:{port}" : $"{clean}:{port}";
            return isIpv6 ? $"[{clean}]" : clean;
        }

        static bool HasIllegalWindowsNameChar(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Normalizes a relative path within an SMB share to canonical forward-slash form
        /// ("dir/sub/file.mp4", or "" for share root). Strictly rejects path traversal (..),
        /// percent-encoded traversal (%2e%2e / %252e%252e), null/control chars, ADS colons,
        /// and excessive path depth or length.
        /// </summary>
        public static bool TryNormalizeRelativePath(string raw, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrEmpty(raw)) return true;
            if (raw.Length > MaxPathLength || HasControlOrFormat(raw)) return false;

            string unified = raw.Replace('\\', '/');
            string[] parts = unified.Split('/');
            var kept = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string seg = parts[i];
                if (seg.Length == 0) continue;
                if (!IsSafeSingleSegment(seg)) return false;
                kept.Add(seg);
                if (kept.Count > MaxPathDepth) return false;
            }

            if (kept.Count == 0)
            {
                normalized = "";
                return true;
            }
            string joined = string.Join("/", kept);
            if (joined.Length > MaxPathLength) return false;
            normalized = joined;
            return true;
        }

        public static bool TryJoinRelativePath(string parentPath, string childSegment, out string joined)
        {
            joined = "";
            if (!TryNormalizeRelativePath(parentPath, out string cleanParent)) return false;
            if (string.IsNullOrWhiteSpace(childSegment) || !IsSafeSingleSegment(childSegment)) return false;
            string combined = string.IsNullOrEmpty(cleanParent) ? childSegment : (cleanParent + "/" + childSegment);
            return TryNormalizeRelativePath(combined, out joined);
        }

        public static bool TryGetParentRelativePath(string relativePath, out string parent)
        {
            parent = "";
            if (!TryNormalizeRelativePath(relativePath, out string clean) || clean.Length == 0)
                return false;
            int slash = clean.LastIndexOf('/');
            parent = slash < 0 ? "" : clean.Substring(0, slash);
            return true;
        }

        public static string ExtractFileName(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath)) return "";
            int slash = Math.Max(relativePath.LastIndexOf('/'), relativePath.LastIndexOf('\\'));
            return slash < 0 ? relativePath : relativePath.Substring(slash + 1);
        }

        /// <summary>
        /// Parses manual user SMB input in host, host:port, smb://host[:port][/share[/path]],
        /// or UNC \\host\share[\path] form. Strictly rejects embedded credentials (user:pass@),
        /// query strings, fragments, non-SMB schemes, and path traversal.
        /// </summary>
        public static bool TryParseSmbInput(
            string raw,
            out string host,
            out int port,
            out string share,
            out string relativePath,
            out string error)
        {
            host = "";
            port = DefaultPort;
            share = "";
            relativePath = "";
            error = "";

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "请输入 SMB 服务器地址（IP、主机名或 smb:// 地址）";
                return false;
            }
            string s = raw.Trim();
            if (s.Length > MaxPathLength + MaxHostLength + 32 || HasControlOrFormat(s))
            {
                error = "SMB 地址过长或包含非法字符";
                return false;
            }
            if (s.IndexOf('@') >= 0)
            {
                error = "禁止在 SMB 地址中内嵌用户名或密码，请在独立凭据栏填写";
                return false;
            }
            if (s.IndexOf('?') >= 0 || s.IndexOf('#') >= 0)
            {
                error = "SMB 地址不支持查询参数或片段标识";
                return false;
            }

            string authorityPart;
            string tailPath = "";

            if (s.StartsWith("\\\\", StringComparison.Ordinal))
            {
                // UNC input: \\host\share\sub\dir
                string rest = s.Substring(2);
                int sep = rest.IndexOfAny(new[] { '\\', '/' });
                if (sep < 0)
                {
                    authorityPart = rest;
                }
                else
                {
                    authorityPart = rest.Substring(0, sep);
                    tailPath = rest.Substring(sep + 1).Replace('\\', '/');
                }
            }
            else if (s.Contains("://"))
            {
                if (!s.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
                {
                    error = "仅支持 smb:// 协议地址、UNC 路径或主机名/IP";
                    return false;
                }
                string rest = s.Substring(6);
                if (rest.IndexOf('\\') >= 0)
                {
                    error = "smb:// 地址禁止包含反斜杠";
                    return false;
                }
                int slash = rest.IndexOf('/');
                if (slash < 0)
                {
                    authorityPart = rest;
                }
                else
                {
                    authorityPart = rest.Substring(0, slash);
                    tailPath = rest.Substring(slash + 1);
                }
            }
            else
            {
                if (s.IndexOf('\\') >= 0)
                {
                    error = "SMB 主机地址格式无效";
                    return false;
                }
                int slash = s.IndexOf('/');
                if (slash < 0)
                {
                    authorityPart = s;
                }
                else
                {
                    authorityPart = s.Substring(0, slash);
                    tailPath = s.Substring(slash + 1);
                }
            }

            if (!TrySplitHostPort(authorityPart, out string rawHost, out int parsedPort))
            {
                error = "SMB 主机名或端口无效（默认端口 445）";
                return false;
            }
            if (!TryNormalizeHost(rawHost, out host))
            {
                error = "SMB 主机名或 IP 格式无效";
                return false;
            }
            port = parsedPort;

            if (!string.IsNullOrEmpty(tailPath))
            {
                string[] rawSegments = tailPath.Split('/');
                var decodedSegments = new List<string>(rawSegments.Length);
                for (int i = 0; i < rawSegments.Length; i++)
                {
                    string seg = rawSegments[i];
                    if (seg.Length == 0) continue;
                    // Reject raw traversal before unescaping AND after unescaping.
                    if (!IsSafeSingleSegment(seg))
                    {
                        error = "SMB 路径包含非法段或路径穿越字符";
                        return false;
                    }
                    string unescaped;
                    try { unescaped = Uri.UnescapeDataString(seg); }
                    catch (UriFormatException)
                    {
                        error = "SMB 路径编码无效";
                        return false;
                    }
                    if (!IsSafeSingleSegment(unescaped))
                    {
                        error = "SMB 路径包含非法段或路径穿越字符";
                        return false;
                    }
                    decodedSegments.Add(unescaped);
                    if (decodedSegments.Count > MaxPathDepth + 1)
                    {
                        error = "SMB 路径层级过深";
                        return false;
                    }
                }
                if (decodedSegments.Count > 0)
                {
                    if (!TryNormalizeShareName(decodedSegments[0], out share))
                    {
                        error = "SMB 共享名无效";
                        return false;
                    }
                    if (decodedSegments.Count > 1)
                    {
                        string rel = string.Join("/", decodedSegments.GetRange(1, decodedSegments.Count - 1));
                        if (!TryNormalizeRelativePath(rel, out relativePath))
                        {
                            error = "SMB 子路径无效或包含非法字符";
                            return false;
                        }
                    }
                }
            }

            return true;
        }

        static bool TrySplitHostPort(string authority, out string hostPart, out int port)
        {
            hostPart = "";
            port = DefaultPort;
            if (string.IsNullOrWhiteSpace(authority)) return false;
            string s = authority.Trim();

            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int close = s.IndexOf(']');
                if (close <= 1) return false;
                hostPart = s.Substring(0, close + 1);
                if (close == s.Length - 1) return true;
                if (s[close + 1] != ':') return false;
                string portStr = s.Substring(close + 2);
                return int.TryParse(portStr, NumberStyles.None, CultureInfo.InvariantCulture, out int p)
                    && p >= 1 && p <= 65535 && TryNormalizePort(p, out port);
            }

            int firstColon = s.IndexOf(':');
            int lastColon = s.LastIndexOf(':');
            if (firstColon < 0)
            {
                hostPart = s;
                return true;
            }
            if (firstColon != lastColon)
            {
                // Raw IPv6 without brackets (no port suffix).
                hostPart = s;
                return true;
            }
            hostPart = s.Substring(0, firstColon);
            string pStr = s.Substring(firstColon + 1);
            if (hostPart.Length == 0 || pStr.Length == 0) return false;
            return int.TryParse(pStr, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
                && parsed >= 1 && parsed <= 65535 && TryNormalizePort(parsed, out port);
        }

        /// <summary>
        /// Builds a canonical credential-free smb:// playback URI for Media3.
        /// Never embeds username or password.
        /// </summary>
        public static string BuildMediaUri(string host, int port, string share, string relativePath)
        {
            if (!TryNormalizeHost(host, out string cleanHost)) return "";
            if (!TryNormalizePort(port, out int cleanPort)) return "";
            if (!TryNormalizeShareName(share, out string cleanShare)) return "";
            if (!TryNormalizeRelativePath(relativePath, out string cleanPath)) return "";

            string authorityHost = cleanHost.IndexOf(':') >= 0 ? "[" + cleanHost + "]" : cleanHost;
            string authority = cleanPort == DefaultPort
                ? authorityHost
                : authorityHost + ":" + cleanPort.ToString(CultureInfo.InvariantCulture);

            var sb = new StringBuilder(64 + cleanPath.Length);
            sb.Append("smb://").Append(authority).Append('/').Append(Uri.EscapeDataString(cleanShare));
            if (cleanPath.Length > 0)
            {
                string[] segs = cleanPath.Split('/');
                for (int i = 0; i < segs.Length; i++)
                {
                    sb.Append('/').Append(Uri.EscapeDataString(segs[i]));
                }
            }
            return sb.ToString();
        }

        public static bool TryParseMediaUri(
            string rawUri,
            out string host,
            out int port,
            out string share,
            out string relativePath)
        {
            host = "";
            port = DefaultPort;
            share = "";
            relativePath = "";
            if (string.IsNullOrWhiteSpace(rawUri) ||
                !rawUri.Trim().StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!TryParseSmbInput(rawUri, out host, out port, out share, out relativePath, out _))
                return false;
            return !string.IsNullOrEmpty(share);
        }

        public static string BuildCatalogItemUri(string serverId, string share, string relativePath)
        {
            string sid = (serverId ?? "").Trim();
            string sh = (share ?? "").Trim();
            string rel = (relativePath ?? "").Trim();
            return "smb:" + Uri.EscapeDataString(sid) + ":" + Uri.EscapeDataString(sh) + ":" + Uri.EscapeDataString(rel);
        }

        public static bool TryParseCatalogItemUri(string uri, out string serverId, out string share, out string relativePath)
        {
            serverId = "";
            share = "";
            relativePath = "";
            if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("smb:", StringComparison.Ordinal))
                return false;
            if (uri.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
                return false;
            string rest = uri.Substring(4);
            int sep1 = rest.IndexOf(':');
            if (sep1 <= 0 || sep1 >= rest.Length - 1) return false;
            int sep2 = rest.IndexOf(':', sep1 + 1);
            if (sep2 <= sep1 + 1) return false;
            try
            {
                serverId = Uri.UnescapeDataString(rest.Substring(0, sep1));
                share = Uri.UnescapeDataString(rest.Substring(sep1 + 1, sep2 - sep1 - 1));
                relativePath = Uri.UnescapeDataString(rest.Substring(sep2 + 1));
            }
            catch (UriFormatException)
            {
                return false;
            }
            if (!IsValidRequiredField(serverId, MaxIdLength)) return false;
            if (!TryNormalizeShareName(share, out share)) return false;
            if (!TryNormalizeRelativePath(relativePath, out relativePath)) return false;
            return true;
        }

        public static bool ValidateCredentials(
            string authMode,
            string domain,
            string username,
            string password,
            out string error)
        {
            error = "";
            string mode = NormalizeAuthMode(authMode);
            if (!IsAllowedAuthMode(mode))
            {
                error = "不支持的 SMB 认证模式";
                return false;
            }
            if (!IsValidOptionalField(domain, MaxDomainLength) ||
                !IsValidOptionalField(username, MaxIdentityLength) ||
                !IsValidOptionalField(password, MaxSecretLength))
            {
                error = "SMB 凭据字段过长或包含非法控制字符";
                return false;
            }
            if (mode == AuthPassword && string.IsNullOrWhiteSpace(username))
            {
                error = "账号密码登录需要填写用户名";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Only preserves an existing stored password when the target host, port, auth mode,
        /// domain, and username are all unchanged. Changing host/port/username always clears the old secret.
        /// </summary>
        public static bool IsSameServerIdentity(
            string oldHost, int oldPort, string oldAuthMode, string oldDomain, string oldUsername,
            string newHost, int newPort, string newAuthMode, string newDomain, string newUsername)
        {
            string oldMode = NormalizeAuthMode(oldAuthMode);
            string newMode = NormalizeAuthMode(newAuthMode);
            if (!string.Equals(oldMode, newMode, StringComparison.Ordinal)) return false;
            if (oldPort != newPort) return false;
            if (!string.Equals((oldHost ?? "").Trim(), (newHost ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (newMode == AuthGuest) return true;
            if (!string.Equals((oldDomain ?? "").Trim(), (newDomain ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            return string.Equals((oldUsername ?? "").Trim(), (newUsername ?? "").Trim(), StringComparison.Ordinal);
        }

        public static bool ShouldPreserveSecret(
            string oldHost, int oldPort, string oldAuthMode, string oldDomain, string oldUsername,
            string newHost, int newPort, string newAuthMode, string newDomain, string newUsername,
            string incomingPassword)
        {
            if (!string.IsNullOrEmpty(incomingPassword)) return false;
            if (!string.Equals(NormalizeAuthMode(oldAuthMode), NormalizeAuthMode(newAuthMode), StringComparison.Ordinal))
                return false;
            if (NormalizeAuthMode(newAuthMode) != AuthPassword) return false;
            if (oldPort != newPort) return false;
            if (!string.Equals((oldHost ?? "").Trim(), (newHost ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.Equals((oldDomain ?? "").Trim(), (newDomain ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            return string.Equals((oldUsername ?? "").Trim(), (newUsername ?? "").Trim(), StringComparison.Ordinal);
        }

        /// <summary>
        /// Redacts any explicit secret strings, embedded URI userinfo, and common credential key/value pairs
        /// before logging or surfacing diagnostics to UI.
        /// </summary>
        public static string RedactSensitive(string text, params string[] secrets)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string result = text;
            if (secrets != null && secrets.Length > 0)
            {
                var ordered = new List<string>(secrets.Length);
                for (int i = 0; i < secrets.Length; i++)
                    if (!string.IsNullOrEmpty(secrets[i])) ordered.Add(secrets[i]);
                ordered.Sort((a, b) => b.Length.CompareTo(a.Length));
                for (int i = 0; i < ordered.Count; i++)
                    result = result.Replace(ordered[i], "***");
            }
            result = UriUserInfoRe.Replace(result, "$1://***@");
            result = KeyValueSecretRe.Replace(result, "$1***");
            return result;
        }

        public static bool IsPrivateLanHost(string host)
        {
            if (!TryNormalizeHost(host, out string clean)) return false;
            if (clean == "localhost" || clean == "::1" || clean.EndsWith(".local", StringComparison.Ordinal))
                return true;
            if (IPAddress.TryParse(clean, out var ip))
            {
                if (IPAddress.IsLoopback(ip)) return true;
                byte[] b = ip.GetAddressBytes();
                if (ip.AddressFamily == AddressFamily.InterNetwork && b.Length == 4)
                {
                    if (b[0] == 10) return true;
                    if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                    if (b[0] == 192 && b[1] == 168) return true;
                    if (b[0] == 169 && b[1] == 254) return true;
                    return false;
                }
                if (ip.AddressFamily == AddressFamily.InterNetworkV6 && b.Length == 16)
                {
                    // Link-local fe80::/10 or Unique Local fc00::/7
                    if ((b[0] & 0xFE) == 0xFC) return true;
                    if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;
                    return false;
                }
            }
            // Single-label NetBIOS/LAN hostnames (e.g. "nas1") have no dot.
            return clean.IndexOf('.') < 0;
        }

        public static int ComputeReconnectDelayMs(int attemptIndex)
        {
            if (attemptIndex < 0 || attemptIndex >= MaxReconnectAttempts) return -1;
            long delay = (long)InitialReconnectDelayMs << attemptIndex;
            return (int)Math.Min(MaxReconnectDelayMs, delay);
        }

        public static bool IsRetryableStatus(uint ntStatus, bool isIoDisconnect)
        {
            if (ntStatus == StatusLogonFailure ||
                ntStatus == StatusAccessDenied ||
                ntStatus == StatusObjectNameNotFound ||
                ntStatus == StatusObjectPathNotFound ||
                ntStatus == StatusBadNetworkName ||
                ntStatus == StatusAccountLockedOut ||
                ntStatus == StatusAccountDisabled ||
                ntStatus == StatusPasswordExpired)
                return false;

            if (isIoDisconnect) return true;

            return ntStatus == StatusUserSessionDeleted ||
                ntStatus == StatusNetworkNameDeleted ||
                ntStatus == StatusFileClosed ||
                ntStatus == StatusNetworkSessionExpired ||
                ntStatus == StatusConnectionDisconnected ||
                ntStatus == StatusConnectionReset ||
                ntStatus == StatusIoTimeout ||
                ntStatus == StatusInsufficientResources;
        }

        public static bool IsHiddenSystemEntry(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            string trimmed = name.Trim();
            if (HiddenSystemNames.Contains(trimmed)) return true;
            if (trimmed.StartsWith("._", StringComparison.Ordinal)) return true;
            return false;
        }

        public static string InferSidecarSubtitleMimeType(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename)) return "";
            string leaf = ExtractFileName(filename);
            int dot = leaf.LastIndexOf('.');
            if (dot <= 0 || dot >= leaf.Length - 1) return "";
            string ext = leaf.Substring(dot).ToLowerInvariant();
            switch (ext)
            {
                case ".srt": return "application/x-subrip";
                case ".vtt":
                case ".webvtt": return "text/vtt";
                case ".ass":
                case ".ssa": return "text/x-ssa";
                case ".ttml":
                case ".dfxp": return "application/ttml+xml";
                default: return "";
            }
        }

        public static bool IsVideoFilename(string name) => RemoteMediaRules.IsVideoFilename(name);
        public static bool IsSubtitleFilename(string name) => !string.IsNullOrEmpty(InferSidecarSubtitleMimeType(name));
        public static bool IsImageFilename(string name) => RemoteMediaRules.IsImageFilename(name);

        public static string ExtractStem(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename)) return "";
            string leaf = ExtractFileName(filename);
            int dot = leaf.LastIndexOf('.');
            return dot > 0 ? leaf.Substring(0, dot) : leaf;
        }

        public static bool IsSidecarPosterForVideo(string videoFilename, string candidateImageName)
        {
            if (!IsVideoFilename(videoFilename) || !IsImageFilename(candidateImageName)) return false;
            string vStem = ExtractStem(videoFilename);
            string iStem = ExtractStem(candidateImageName);
            if (vStem.Length == 0 || iStem.Length == 0) return false;
            return string.Equals(iStem, vStem, StringComparison.OrdinalIgnoreCase)
                || string.Equals(iStem, vStem + "-poster", StringComparison.OrdinalIgnoreCase)
                || string.Equals(iStem, vStem + "-thumb", StringComparison.OrdinalIgnoreCase)
                || string.Equals(iStem, vStem + "-fanart", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsSidecarSubtitleForVideo(string videoFilename, string candidateSubtitleName)
        {
            if (!IsVideoFilename(videoFilename) || !IsSubtitleFilename(candidateSubtitleName)) return false;
            string vStem = ExtractStem(videoFilename);
            string sStem = ExtractStem(candidateSubtitleName);
            if (vStem.Length == 0 || sStem.Length == 0) return false;
            if (string.Equals(sStem, vStem, StringComparison.OrdinalIgnoreCase)) return true;
            return sStem.Length > vStem.Length + 1 &&
                sStem.StartsWith(vStem + ".", StringComparison.OrdinalIgnoreCase);
        }

        public static List<SmbDirectoryItem> SortEntries(IReadOnlyList<SmbDirectoryItem> items, SmbSortMode mode)
        {
            var result = new List<SmbDirectoryItem>();
            if (items == null) return result;
            for (int i = 0; i < items.Count; i++)
                if (items[i] != null) result.Add(items[i]);

            result.Sort((a, b) =>
            {
                // Directories/shares always sort ahead of files.
                if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;

                int cmp = 0;
                switch (mode)
                {
                    case SmbSortMode.NameDesc:
                        cmp = StringComparer.OrdinalIgnoreCase.Compare(b.Name ?? "", a.Name ?? "");
                        break;
                    case SmbSortMode.Newest:
                        cmp = CompareNullableTimestamp(a.ModifiedUtcMs, b.ModifiedUtcMs, descending: true);
                        break;
                    case SmbSortMode.Oldest:
                        cmp = CompareNullableTimestamp(a.ModifiedUtcMs, b.ModifiedUtcMs, descending: false);
                        break;
                    case SmbSortMode.SizeDesc:
                        if (!a.IsDirectory) cmp = b.SizeBytes.CompareTo(a.SizeBytes);
                        break;
                    default:
                        cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name ?? "", b.Name ?? "");
                        break;
                }
                if (cmp != 0) return cmp;
                return StringComparer.OrdinalIgnoreCase.Compare(a.Name ?? "", b.Name ?? "");
            });
            return result;
        }

        static int CompareNullableTimestamp(long aMs, long bMs, bool descending)
        {
            bool aValid = aMs > 0L;
            bool bValid = bMs > 0L;
            if (!aValid && !bValid) return 0;
            if (!aValid) return 1; // Missing timestamps always sort last.
            if (!bValid) return -1;
            return descending ? bMs.CompareTo(aMs) : aMs.CompareTo(bMs);
        }

        public static void ComputePageSlice(
            int totalCount,
            int page,
            int pageSize,
            out int startIndex,
            out int count,
            out int totalPages,
            out bool hasPrevious,
            out bool hasNext)
        {
            int safeTotal = Math.Max(0, totalCount);
            int safeSize = Math.Max(1, pageSize);
            totalPages = Math.Max(1, (safeTotal + safeSize - 1) / safeSize);
            int clampedPage = Math.Max(1, Math.Min(page, totalPages));
            startIndex = (clampedPage - 1) * safeSize;
            count = Math.Max(0, Math.Min(safeSize, safeTotal - startIndex));
            hasPrevious = clampedPage > 1;
            hasNext = clampedPage < totalPages;
        }
    }
}
