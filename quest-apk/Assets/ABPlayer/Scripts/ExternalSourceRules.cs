using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ABPlayer
{
    /// <summary>
    /// Pure, Unity-free validation and routing helpers for external media-source providers.
    /// Compiled into both the Unity project and Tools/PlaybackRules.Tests.
    /// </summary>
    public static class ExternalSourceRules
    {
        public const string SourceId = "ext_source";
        public const string DefaultDisplayName = "第三方源";
        public const string DialectTvCore1 = "tvcore-1";
        public const string ProviderAction = "com.abplayer.action.MEDIA_PROVIDER";
        public const string ProviderAuthAction = "com.abplayer.action.MEDIA_PROVIDER_AUTH";
        public const string ProviderAuthModeExtra = "com.abplayer.extra.MODE_ID";
        public const string AuthNone = "none";
        public const string AuthPassword = "password";
        public const string AuthBearer = "bearer";

        // UI preferences are normalized across sources. Provider IDs are case-sensitive.
        public static string ProviderQualityId(string preference, IReadOnlyDictionary<string, string> offered)
        {
            if (string.IsNullOrWhiteSpace(preference) || string.Equals(preference, "auto", StringComparison.OrdinalIgnoreCase))
                return "";
            if (offered != null && offered.TryGetValue(preference, out string id)) return id;
            // The first play request can precede the provider's list of qualities.
            return QualityHeight(preference) > 0 ? preference.ToUpperInvariant() : preference;
        }

        static int QualityHeight(string key) => key switch
        {
            "8k" => 4320, "4k" => 2160, "2k" => 1440,
            "1080p" or "1080p60" => 1080, "720p" or "720p60" => 720,
            "540p" => 540, "480p" => 480, "360p" => 360, _ => 0
        };

        public static bool BelowRequestedQuality(string preference, int width, int height) =>
            width > 0 && height > 0 && Math.Min(width, height) < QualityHeight(preference);

        public static string NormalizeAuthMode(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant();
            return m == AuthNone || m == AuthPassword || m == AuthBearer ? m : AuthPassword;
        }

        public static string NormalizeDialect(string dialect)
        {
            string d = (dialect ?? "").Trim().ToLowerInvariant();
            return string.IsNullOrEmpty(d) ? DialectTvCore1 : d;
        }

        public static bool IsSupportedProtocolVersion(string version)
        {
            string v = (version ?? "").Trim();
            if (v.Length == 0) return true;
            return v.StartsWith("tvcore-", StringComparison.OrdinalIgnoreCase);
        }

        // A lost POST response can hide a successful session change. Only replay
        // /play if tvcore explicitly rejected it before creating the session.
        internal static bool CanRetryLocalRequest(string method, string path, long status, string code, string action)
        {
            if (status == 401 || status == 403)
                return string.IsNullOrEmpty(code) || code == "unauthorized";
            if (status == 0) return method == "GET";
            if (method != "GET" && !(method == "POST" && path == "/api/v1/play")) return false;
            return action == "retry" &&
                ((status == 502 && code == "upstream") || (status == 504 && code == "timeout"));
        }

        // A late response or retry for a superseded /api/v1/play request (or after switching
        // the active external source) must abort without re-issuing playback or rebinding.
        internal static bool IsRequestSuperseded(bool endpointChanged, bool isPlayRequest, int requestSeq, int latestPlaySeq) =>
            endpointChanged || (isPlayRequest && requestSeq != latestPlaySeq);

        // When a local bound request hits a disconnect or stale-token failure without an
        // immediate auto-retry (e.g. POST /api/v1/play on status 0, or attempt 1 failure),
        // mark the cached binding stale so the next manual retry re-handshakes for a new origin.
        internal static bool ShouldInvalidateLocalBinding(bool local, bool connectionError, bool authError, bool retryLocal, int attempt)
        {
            if (!local) return false;
            if (connectionError) return !retryLocal || attempt > 0;
            if (authError) return retryLocal && attempt > 0;
            return false;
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

        public static bool TryNormalizeOrigin(string raw, out string origin)
        {
            origin = "";
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim().TrimEnd('/');
            if (s.Length == 0) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '@' || c == '\\')
                    return false;
            }
            if (!s.Contains("://")) s = "http://" + s;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            if (uri.Host.Length == 0 || uri.Port <= 0 || uri.Port > 65535) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
            if (uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
            origin = uri.GetLeftPart(UriPartial.Authority);
            return true;
        }

        public static bool IsLoopbackOrigin(string raw)
        {
            if (!TryNormalizeOrigin(raw, out var norm) || !Uri.TryCreate(norm, UriKind.Absolute, out var uri))
                return false;
            string h = (uri.Host ?? "").Trim().ToLowerInvariant();
            return h == "127.0.0.1" || h == "localhost" || h == "::1" || h == "[::1]";
        }

        public static bool IsSameOrigin(string origin, string targetUrl)
        {
            if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(targetUrl)) return false;
            if (targetUrl.Contains("\\")) return false;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var baseUri) ||
                !Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri))
                return false;
            if (!string.IsNullOrEmpty(targetUri.UserInfo)) return false;
            return string.Equals(baseUri.Scheme, targetUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(baseUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase) &&
                   baseUri.Port == targetUri.Port;
        }

        public static bool HasAllowedAuthOrigin(string origin, string mediaOrigin, string authMode, string targetUrl)
        {
            if (string.IsNullOrWhiteSpace(targetUrl)) return false;
            if (!string.IsNullOrWhiteSpace(origin) && IsSameOrigin(origin, targetUrl))
                return true;
            return NormalizeAuthMode(authMode) == AuthBearer &&
                   !string.IsNullOrWhiteSpace(mediaOrigin) &&
                   IsLoopbackOrigin(mediaOrigin) &&
                   IsSameOrigin(mediaOrigin, targetUrl);
        }

        public static string ResolveMediaUrl(string origin, string mediaOrigin, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(mediaOrigin))
                return ResolveUrl(origin, trimmed);
            return ResolveUrl(mediaOrigin, trimmed);
        }

        public static string ResolveUrl(string origin, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                if (Uri.TryCreate(origin, UriKind.Absolute, out var o))
                    return o.Scheme + ":" + trimmed;
                return "https:" + trimmed;
            }
            if (trimmed.StartsWith("/", StringComparison.Ordinal) &&
                Uri.TryCreate(origin, UriKind.Absolute, out var root) &&
                Uri.TryCreate(root, trimmed, out var resolved) &&
                (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps))
                return resolved.AbsoluteUri;
            return "";
        }

        public static string TryParseCookieHeader(string setCookieHeader)
        {
            if (string.IsNullOrWhiteSpace(setCookieHeader))
                return "";
            var names = new System.Collections.Generic.List<string>();
            var values = new System.Collections.Generic.List<string>();
            int idx = 0, len = setCookieHeader.Length;
            while (idx < len)
            {
                while (idx < len && (setCookieHeader[idx] == ' ' || setCookieHeader[idx] == ',' ||
                    setCookieHeader[idx] == '\t' || setCookieHeader[idx] == '\r' || setCookieHeader[idx] == '\n'))
                    idx++;
                if (idx >= len) break;
                int eq = setCookieHeader.IndexOf('=', idx);
                int nextDelim = setCookieHeader.IndexOfAny(new[] { ',', '\r', '\n' }, idx);
                if (eq < 0 || (nextDelim >= 0 && eq > nextDelim))
                {
                    idx = nextDelim < 0 ? len : nextDelim + 1;
                    continue;
                }
                string name = setCookieHeader.Substring(idx, eq - idx).Trim();
                int valEnd = setCookieHeader.IndexOfAny(new[] { ';', ',', '\r', '\n' }, eq + 1);
                if (valEnd < 0) valEnd = len;
                string val = setCookieHeader.Substring(eq + 1, valEnd - eq - 1).Trim();
                bool deleted = false;
                int scan = valEnd;
                while (scan < len && setCookieHeader[scan] == ';')
                {
                    scan++;
                    int attrStart = scan;
                    bool seenExpiresComma = false;
                    while (scan < len && setCookieHeader[scan] != ';' && setCookieHeader[scan] != '\r' && setCookieHeader[scan] != '\n')
                    {
                        if (setCookieHeader[scan] == ',')
                        {
                            string soFar = setCookieHeader.Substring(attrStart, scan - attrStart).TrimStart();
                            if (!seenExpiresComma && soFar.StartsWith("expires=", StringComparison.OrdinalIgnoreCase))
                            {
                                seenExpiresComma = true;
                                scan++;
                                continue;
                            }
                            break;
                        }
                        scan++;
                    }
                    string attr = setCookieHeader.Substring(attrStart, scan - attrStart).Trim();
                    if (attr.StartsWith("max-age=", StringComparison.OrdinalIgnoreCase) &&
                        long.TryParse(attr.Substring(8).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long age) &&
                        age <= 0)
                        deleted = true;
                }
                bool validName = name.Length > 0 && name.IndexOfAny(new[] { ';', ',', ' ', '\t', '\r', '\n' }) < 0 && !HasControlOrFormat(name);
                if (validName)
                {
                    int existing = names.IndexOf(name);
                    if (deleted || val.Length == 0 || HasControlOrFormat(val))
                    {
                        if (existing >= 0) { names.RemoveAt(existing); values.RemoveAt(existing); }
                    }
                    else if (existing >= 0) values[existing] = val;
                    else { names.Add(name); values.Add(val); }
                }
                idx = scan < len ? scan + 1 : len;
            }
            if (names.Count == 0) return "";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < names.Count; i++)
            {
                if (i > 0) sb.Append("; ");
                sb.Append(names[i]).Append('=').Append(values[i]);
            }
            return sb.ToString();
        }

        public static string TryParseCookieValue(string setCookieHeader, string cookieName)
        {
            if (string.IsNullOrWhiteSpace(setCookieHeader) || string.IsNullOrWhiteSpace(cookieName))
                return "";
            string target = cookieName.Trim() + "=";
            // Handle single or comma-merged Set-Cookie headers safely without splitting on Expires dates.
            int idx = 0;
            while (idx < setCookieHeader.Length)
            {
                int found = setCookieHeader.IndexOf(target, idx, StringComparison.Ordinal);
                if (found < 0) return "";
                bool atBoundary = found == 0;
                if (!atBoundary)
                {
                    int prev = found - 1;
                    while (prev >= 0 && setCookieHeader[prev] == ' ') prev--;
                    atBoundary = prev < 0 || setCookieHeader[prev] == ',';
                }
                if (atBoundary)
                {
                    int start = found + target.Length;
                    int end = setCookieHeader.IndexOfAny(new[] { ';', ',', '\r', '\n' }, start);
                    if (end < 0) end = setCookieHeader.Length;
                    string val = setCookieHeader.Substring(start, end - start).Trim();
                    if (val.Length > 0 && !HasControlOrFormat(val)) return val;
                }
                idx = found + target.Length;
            }
            return "";
        }

        public static string BuildItemUri(string modeId, string itemId, string routeId = "", int episodeIndex = -1)
        {
            string m = Uri.EscapeDataString((modeId ?? "").Trim());
            string id = Uri.EscapeDataString((itemId ?? "").Trim());
            if (episodeIndex < 0 && string.IsNullOrEmpty(routeId))
                return $"ext:{m}/{id}";
            string r = Uri.EscapeDataString((routeId ?? "").Trim());
            return $"ext:{m}/{id}/{r}/{episodeIndex}";
        }

        public static bool TryParseItemUri(string uri, out string modeId, out string itemId, out string routeId, out int episodeIndex)
        {
            modeId = "";
            itemId = "";
            routeId = "";
            episodeIndex = -1;
            if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("ext:", StringComparison.Ordinal))
                return false;
            string rest = uri.Substring(4);
            string[] parts = rest.Split('/');
            if (parts.Length < 2) return false;
            modeId = Uri.UnescapeDataString(parts[0]);
            itemId = Uri.UnescapeDataString(parts[1]);
            if (parts.Length >= 4)
            {
                routeId = Uri.UnescapeDataString(parts[2]);
                int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out episodeIndex);
            }
            return !string.IsNullOrEmpty(modeId) && !string.IsNullOrEmpty(itemId);
        }

        public static double EpisodeResumeSeconds(double seconds, double duration)
        {
            if (!double.IsFinite(seconds) || seconds <= 0) return 0;
            // Provider durations can be rounded down to whole seconds.
            if (duration > 0 && seconds >= duration - Math.Min(2d, duration * 0.1d)) return 0;
            return seconds;
        }

        public static string MimeTypeForStreamType(string streamType)
        {
            string s = (streamType ?? "").Trim().ToLowerInvariant();
            if (s == "hls") return "application/x-mpegURL";
            if (s == "dash") return "application/dash+xml";
            return "";
        }

        /// <summary>
        /// Resolves the next pagination cursor for tvcore-1 feed and search responses.
        /// Honors explicit hasMore=false as end-of-list, while accepting a non-empty nextCursor
        /// when hasMore is true or omitted by a provider.
        /// </summary>
        public static string ResolveNextCursor(bool? hasMore, string nextCursor)
        {
            if (hasMore == false) return "";
            return (nextCursor ?? "").Trim();
        }

        /// <summary>
        /// Resolves the next cursor for tvcore-1 /api/v1/search responses without borrowing cursors
        /// from unrelated modes or overriding an explicit stop from the requested mode.
        /// </summary>
        public static string ResolveSearchNextCursor(
            string requestedModeId,
            IReadOnlyList<(string modeId, bool? hasMore, string nextCursor)> sections,
            bool? rootHasMore,
            string rootNextCursor)
        {
            string targetMode = (requestedModeId ?? "").Trim();
            bool scoped = targetMode.Length > 0;
            bool sawMatchingSection = false;
            if (sections != null)
            {
                for (int i = 0; i < sections.Count; i++)
                {
                    var sec = sections[i];
                    string secMode = (sec.modeId ?? "").Trim();
                    if (scoped)
                    {
                        if (!string.Equals(secMode, targetMode, StringComparison.Ordinal))
                            continue;
                        sawMatchingSection = true;
                    }
                    string nc = ResolveNextCursor(sec.hasMore, sec.nextCursor);
                    if (nc.Length > 0) return nc;
                }
            }
            if (scoped && sawMatchingSection) return "";
            return ResolveNextCursor(rootHasMore, rootNextCursor);
        }

        // tvcore-1 parses "filter" as an inner query string, including on cursor pages.
        internal static string FeedPath(string mode, string channel, string cursor,
            IEnumerable<KeyValuePair<string, string>> selections)
        {
            var path = new StringBuilder("/api/v1/modes/").Append(Uri.EscapeDataString(mode)).Append("/feed");
            char separator = '?';
            void Add(string key, string value)
            {
                if (string.IsNullOrEmpty(value)) return;
                path.Append(separator).Append(key).Append('=').Append(Uri.EscapeDataString(value));
                separator = '&';
            }
            Add("channel", channel);
            var filter = new StringBuilder();
            if (selections != null)
                foreach (var pair in selections)
                {
                    if (string.IsNullOrEmpty(pair.Key) || string.IsNullOrEmpty(pair.Value)) continue;
                    if (filter.Length > 0) filter.Append('&');
                    filter.Append(Uri.EscapeDataString(pair.Key)).Append('=').Append(Uri.EscapeDataString(pair.Value));
                }
            Add("filter", filter.ToString());
            Add("cursor", cursor);
            return path.ToString();
        }

        internal static float CoverAspect(string aspect, bool isVertical)
        {
            var parts = aspect?.Split(':');
            if (parts?.Length == 2 && int.TryParse(parts[0], out int w) && w > 0 &&
                int.TryParse(parts[1], out int h) && h > 0)
                return Math.Max(9f / 16f, Math.Min(16f / 9f, (float)w / h));
            return isVertical ? 9f / 16f : 0f;
        }

        public static bool IsPortraitAspect(string aspect, bool isVertical)
        {
            if (isVertical) return true;
            string a = (aspect ?? "").Trim();
            return a == "2:3" || a == "3:4" || a == "9:16";
        }

        public static bool SupportsAuthMode(bool hasAuthUi, string[] authModes, bool canImport, string modeId)
        {
            if (!hasAuthUi || string.IsNullOrWhiteSpace(modeId)) return false;
            if (authModes == null || authModes.Length == 0) return canImport;
            string target = modeId.Trim();
            for (int i = 0; i < authModes.Length; i++)
            {
                string entry = (authModes[i] ?? "").Trim();
                if (entry.Length > 0 && string.Equals(entry, target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static bool ShouldShowModeAuth(bool signedIn, bool needsLogin, bool canQr, bool hasQrCap, bool supportsProviderAuth) =>
            signedIn || supportsProviderAuth || canQr || hasQrCap || needsLogin;

        static bool HasCapability(string[] capabilities, string name) =>
            capabilities != null && Array.Exists(capabilities,
                c => string.Equals(c?.Trim(), name, StringComparison.OrdinalIgnoreCase));

        public static bool IsComicMode(string group, string[] capabilities) => HasCapability(capabilities, "comic");
        public static bool IsMusicMode(string group, string[] capabilities) => HasCapability(capabilities, "music");
        public static bool IsLoungeMode(string group, string[] capabilities) =>
            IsComicMode(group, capabilities) || IsMusicMode(group, capabilities);

        public static bool SupportsAuthorFeed(string group, string[] capabilities)
        {
            if (HasCapability(capabilities, "author") ||
                HasCapability(capabilities, "creator") ||
                HasCapability(capabilities, "profile"))
                return true;
            string g = (group ?? "").Trim().ToLowerInvariant();
            return g == "short_video" || g == "video_community";
        }

        public static string AuthorChannelForId(string authorId)
        {
            string id = (authorId ?? "").Trim();
            if (id.Length == 0) return "";
            return id.StartsWith("author:", StringComparison.Ordinal) ? id : "author:" + id;
        }

        public static bool IsAuthorChannel(string channelId) =>
            !string.IsNullOrEmpty(channelId) &&
            channelId.StartsWith("author:", StringComparison.Ordinal) &&
            channelId.Length > 7;

        public static string TryParseAuthorCardChannel(string cardId, string authorId)
        {
            string id = (cardId ?? "").Trim();
            string aid = (authorId ?? "").Trim();
            if (aid.Length == 0) return null;
            if (id.StartsWith("user:", StringComparison.Ordinal) && id.Length > 5 && id.Substring(5) == aid)
                return "author:" + aid;
            if (id.StartsWith("author:", StringComparison.Ordinal) && id.Length > 7 && id.Substring(7) == aid)
                return "author:" + aid;
            return null;
        }

        public static bool IsAuthorHeroCard(string cardId, string cardAuthorId, string channelId)
        {
            if (!IsAuthorChannel(channelId)) return false;
            string expectedId = channelId.Substring(7).Trim();
            if (expectedId.Length == 0) return false;
            string parsed = TryParseAuthorCardChannel(cardId, cardAuthorId);
            if (!string.IsNullOrEmpty(parsed))
                return string.Equals(parsed, "author:" + expectedId, StringComparison.Ordinal);
            string id = (cardId ?? "").Trim();
            return id == "user:" + expectedId || id == "author:" + expectedId;
        }

        public static string FormatAuthorHeader(string name, string subtitle)
        {
            string n = (name ?? "").Trim();
            string s = (subtitle ?? "").Trim();
            if (n.Length == 0) return s.Length > 0 ? s : "作者主页";
            return s.Length > 0 ? $"{n}  ·  {s}" : n;
        }

        public static bool IsVideoMode(string group, string[] capabilities)
        {
            string g = (group ?? "").Trim().ToLowerInvariant();
            if (g == "read_listen") return false;
            if (capabilities != null && capabilities.Length > 0)
            {
                bool hasReader = false;
                bool hasOther = false;
                for (int i = 0; i < capabilities.Length; i++)
                {
                    string c = (capabilities[i] ?? "").Trim().ToLowerInvariant();
                    if (c == "reader") hasReader = true;
                    else if (c == "home" || c == "catalog" || c == "short_drama") hasOther = true;
                }
                if (hasReader && !hasOther) return false;
            }
            return true;
        }

        /// <summary>
        /// Formats a JSON integer scalar (including BigInteger values outside Int64 range)
        /// into lossless invariant decimal text without throwing on non-IConvertible types.
        /// </summary>
        public static string FormatIntegerTokenValue(object value)
        {
            if (value == null) return "";
            if (value is string s) return s;
            if (value is IFormattable fmt)
            {
                try
                {
                    return fmt.ToString("D", CultureInfo.InvariantCulture);
                }
                catch (FormatException)
                {
                    return fmt.ToString(null, CultureInfo.InvariantCulture);
                }
            }
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }

        public static bool? TryParseIntegerBool(string decimalText)
        {
            string s = (decimalText ?? "").Trim();
            if (s.Length == 0) return null;
            int start = s[0] == '-' || s[0] == '+' ? 1 : 0;
            if (start >= s.Length) return null;
            bool nonZero = false;
            for (int i = start; i < s.Length; i++)
            {
                char c = s[i];
                if (c < '0' || c > '9') return null;
                if (c != '0') nonZero = true;
            }
            return nonZero;
        }

        public static int TryParseBoundedInt(string decimalText, int fallback = 0)
        {
            string s = (decimalText ?? "").Trim();
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : fallback;
        }

        public static List<string> ApplySavedOrder(IReadOnlyList<string> currentIds, IReadOnlyList<string> savedOrder)
        {
            var result = new List<string>();
            if (currentIds == null || currentIds.Count == 0) return result;
            var present = new HashSet<string>(StringComparer.Ordinal);
            var uniqueCurrent = new List<string>(currentIds.Count);
            for (int i = 0; i < currentIds.Count; i++)
            {
                string id = currentIds[i];
                if (!string.IsNullOrEmpty(id) && present.Add(id))
                    uniqueCurrent.Add(id);
            }
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            if (savedOrder != null)
            {
                for (int i = 0; i < savedOrder.Count; i++)
                {
                    string id = savedOrder[i];
                    if (!string.IsNullOrEmpty(id) && present.Contains(id) && emitted.Add(id))
                        result.Add(id);
                }
            }
            for (int i = 0; i < uniqueCurrent.Count; i++)
            {
                if (emitted.Add(uniqueCurrent[i]))
                    result.Add(uniqueCurrent[i]);
            }
            return result;
        }

        public static List<string> ReorderId(IReadOnlyList<string> currentIds, string targetId, int targetIndex)
        {
            var result = ApplySavedOrder(currentIds, null);
            if (string.IsNullOrEmpty(targetId) || result.Count <= 1) return result;
            int from = result.IndexOf(targetId);
            if (from < 0) return result;
            int to = Math.Max(0, Math.Min(result.Count - 1, targetIndex));
            if (from == to) return result;
            result.RemoveAt(from);
            result.Insert(to, targetId);
            return result;
        }

        public static string ResolveActiveModeId(IReadOnlyList<string> orderedIds, string currentModeId, string savedModeId)
        {
            if (orderedIds == null || orderedIds.Count == 0) return "";
            if (!string.IsNullOrEmpty(currentModeId))
            {
                for (int i = 0; i < orderedIds.Count; i++)
                    if (string.Equals(orderedIds[i], currentModeId, StringComparison.Ordinal))
                        return currentModeId;
            }
            if (!string.IsNullOrEmpty(savedModeId))
            {
                for (int i = 0; i < orderedIds.Count; i++)
                    if (string.Equals(orderedIds[i], savedModeId, StringComparison.Ordinal))
                        return savedModeId;
            }
            return orderedIds[0] ?? "";
        }
    }
}
