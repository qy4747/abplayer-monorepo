using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    public enum PlaybackLoadingStage
    {
        Idle = 0,
        Connecting = 1,
        ReadingMedia = 2,
        Buffering = 3,
        Ready = 4,
        Error = 5
    }

    public readonly struct PlaybackLoadingSnapshot
    {
        public readonly PlaybackLoadingStage Stage;
        public readonly long ElapsedWaitMs;
        public readonly long BytesPerSec;
        public readonly long TotalMediaBytes;
        public readonly long LastByteProgressMs;
        public readonly long LastByteAgoMs;
        public readonly bool HasByteMeasurement;
        public readonly bool IsSeekOrRebuffer;
        public readonly bool IsPaused;
        public readonly bool TimeoutExtended;
        public readonly long RemainingTimeoutMs;
        public readonly string ErrorCode;
        public readonly string ErrorCategory;
        public readonly string ErrorDetail;

        public PlaybackLoadingSnapshot(
            PlaybackLoadingStage stage,
            long elapsedWaitMs = 0L,
            long bytesPerSec = 0L,
            long totalMediaBytes = 0L,
            long lastByteProgressMs = -1L,
            long lastByteAgoMs = -1L,
            bool hasByteMeasurement = false,
            bool isSeekOrRebuffer = false,
            bool isPaused = false,
            bool timeoutExtended = false,
            long remainingTimeoutMs = 0L,
            string errorCode = "",
            string errorCategory = "",
            string errorDetail = "")
        {
            Stage = stage;
            ElapsedWaitMs = elapsedWaitMs < 0L ? 0L : elapsedWaitMs;
            BytesPerSec = bytesPerSec < 0L ? 0L : bytesPerSec;
            TotalMediaBytes = totalMediaBytes < 0L ? 0L : totalMediaBytes;
            LastByteProgressMs = lastByteProgressMs;
            LastByteAgoMs = lastByteAgoMs;
            HasByteMeasurement = hasByteMeasurement;
            IsSeekOrRebuffer = isSeekOrRebuffer;
            IsPaused = isPaused;
            TimeoutExtended = timeoutExtended;
            RemainingTimeoutMs = remainingTimeoutMs < 0L ? 0L : remainingTimeoutMs;
            ErrorCode = errorCode ?? "";
            ErrorCategory = errorCategory ?? "";
            ErrorDetail = errorDetail ?? "";
        }

        public bool IsActiveLoading =>
            Stage == PlaybackLoadingStage.Connecting ||
            Stage == PlaybackLoadingStage.ReadingMedia ||
            Stage == PlaybackLoadingStage.Buffering;

        public static PlaybackLoadingSnapshot Idle => new PlaybackLoadingSnapshot(PlaybackLoadingStage.Idle);
        public static PlaybackLoadingSnapshot Ready => new PlaybackLoadingSnapshot(PlaybackLoadingStage.Ready);
    }

    public readonly struct StallWatchdogResult
    {
        public readonly bool IsTimedOut;
        public readonly bool IsTimeoutExtended;
        public readonly bool IsActivelyFlowing;
        public readonly long ElapsedWaitMs;
        public readonly long StalledForMs;
        public readonly long RemainingTimeoutMs;
        public readonly long TimeoutLimitMs;

        public StallWatchdogResult(
            bool isTimedOut,
            bool isTimeoutExtended,
            bool isActivelyFlowing,
            long elapsedWaitMs,
            long stalledForMs,
            long remainingTimeoutMs,
            long timeoutLimitMs)
        {
            IsTimedOut = isTimedOut;
            IsTimeoutExtended = isTimeoutExtended;
            IsActivelyFlowing = isActivelyFlowing;
            ElapsedWaitMs = elapsedWaitMs;
            StalledForMs = stalledForMs;
            RemainingTimeoutMs = remainingTimeoutMs;
            TimeoutLimitMs = timeoutLimitMs;
        }
    }

    /// <summary>
    /// 1-second sliding-window media byte-rate meter (10 x 100 ms buckets).
    /// Mirrors VodLoadControl.MediaTransferMeter for deterministic rules tests and desktop fallback.
    /// </summary>
    public sealed class ByteRateSlidingWindow
    {
        const long BucketMs = 100L;
        const int BucketCount = 10;

        readonly long[] bucketBytes = new long[BucketCount];
        readonly long[] bucketSlot = new long[BucketCount];
        long firstByteMs = -1L;

        public long TotalBytes { get; private set; }
        public long LastByteProgressMs { get; private set; } = -1L;
        public bool HasMeasurement { get; private set; }

        public ByteRateSlidingWindow()
        {
            Reset();
        }

        public void Reset()
        {
            for (int i = 0; i < BucketCount; i++)
            {
                bucketBytes[i] = 0L;
                bucketSlot[i] = -1L;
            }
            firstByteMs = -1L;
            TotalBytes = 0L;
            LastByteProgressMs = -1L;
            HasMeasurement = false;
        }

        public void RecordBytes(long bytes, long nowMs)
        {
            if (bytes <= 0L || nowMs < 0L) return;
            long slot = nowMs / BucketMs;
            int idx = (int)(slot % BucketCount);
            if (idx < 0) idx += BucketCount;
            if (bucketSlot[idx] != slot)
            {
                bucketSlot[idx] = slot;
                bucketBytes[idx] = 0L;
            }
            bucketBytes[idx] += bytes;
            TotalBytes += bytes;
            if (firstByteMs < 0L) firstByteMs = nowMs;
            if (nowMs >= LastByteProgressMs) LastByteProgressMs = nowMs;
            HasMeasurement = true;
        }

        public long GetBytesPerSecond(long nowMs)
        {
            if (!HasMeasurement || nowMs < 0L) return 0L;
            long currentSlot = nowMs / BucketMs;
            long sum = 0L;
            for (int i = 0; i < BucketCount; i++)
            {
                long s = bucketSlot[i];
                if (s >= 0L)
                {
                    long age = currentSlot - s;
                    if (age >= 0L && age < BucketCount)
                        sum += bucketBytes[i];
                }
            }
            if (sum <= 0L) return 0L;
            if (firstByteMs >= 0L && nowMs >= firstByteMs && (nowMs - firstByteMs) < 1000L)
            {
                long spanMs = Math.Max(250L, nowMs - firstByteMs);
                return (sum * 1000L) / spanMs;
            }
            return sum;
        }
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) loading telemetry, active-flow stall watchdog,
    /// transfer speed formatting, and sanitized error classification rules.
    /// </summary>
    public static class PlaybackLoadingRules
    {
        public const long InitialOpenStallTimeoutMs = 60_000L;
        public const long SeekRebufferStallTimeoutMs = 30_000L;
        public const long ActiveFlowWindowMs = 5_000L;

        static readonly Regex UrlPattern = new Regex(
            @"(?:https?|rtsp|rtmp|file|ftp|ws|wss)://[^\s""'<>\]\)]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static readonly Regex CookieHeaderPattern = new Regex(
            @"(?i)\b(set-cookie|cookie)\s*[:=]\s*[^\s;,\r\n]+(?:\s*;\s*[^\s;,\r\n]+)*",
            RegexOptions.Compiled);

        static readonly Regex QuotedSensitivePattern = new Regex(
            @"(?i)\b(access_token|api_key|apikey|x-emby-token|x-mediabrowser-token|authorization|token|sign|sig|signature|auth_key|auth|key|password|passwd|pwd|secret|session_id|sessdata)\s*[:=]\s*(?:""[^""]*""|'[^']*')",
            RegexOptions.Compiled);

        static readonly Regex AuthSchemePattern = new Regex(
            @"(?i)\b(Bearer|Basic|Digest)\s+[A-Za-z0-9\-._~+/=]+",
            RegexOptions.Compiled);

        static readonly Regex SensitiveKeyValuePattern = new Regex(
            @"(?i)\b(access_token|api_key|apikey|x-emby-token|x-mediabrowser-token|authorization|token|sign|sig|signature|auth_key|auth|key|password|passwd|pwd|secret|session_id|sessdata)\s*[:=]\s*(?:(?:Bearer|Basic|Digest)\s+)?[^\s,;""'&\}\]\)]+",
            RegexOptions.Compiled);

        static readonly Regex MultiSpacePattern = new Regex(
            @"\s+",
            RegexOptions.Compiled);

        public static PlaybackLoadingStage ParseStage(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return PlaybackLoadingStage.Idle;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "connecting": return PlaybackLoadingStage.Connecting;
                case "readingmedia":
                case "reading_media": return PlaybackLoadingStage.ReadingMedia;
                case "buffering": return PlaybackLoadingStage.Buffering;
                case "ready": return PlaybackLoadingStage.Ready;
                case "error": return PlaybackLoadingStage.Error;
                default: return PlaybackLoadingStage.Idle;
            }
        }

        public static string GetStageLabel(PlaybackLoadingStage stage)
        {
            switch (stage)
            {
                case PlaybackLoadingStage.Connecting: return "连接中";
                case PlaybackLoadingStage.ReadingMedia: return "读取媒体";
                case PlaybackLoadingStage.Buffering: return "缓冲中";
                case PlaybackLoadingStage.Ready: return "已就绪";
                case PlaybackLoadingStage.Error: return "加载失败";
                default: return "";
            }
        }

        public static string FormatTransferSpeed(long bytesPerSec, bool hasMeasurement)
        {
            if (bytesPerSec <= 0L)
                return hasMeasurement ? "0 B/s" : "";
            const double KiB = 1024.0;
            const double MiB = 1024.0 * 1024.0;
            if (bytesPerSec >= (long)MiB)
            {
                double mb = bytesPerSec / MiB;
                return mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB/s";
            }
            if (bytesPerSec >= (long)KiB)
            {
                double kb = bytesPerSec / KiB;
                return Math.Round(kb).ToString("0", CultureInfo.InvariantCulture) + " KB/s";
            }
            return bytesPerSec.ToString(CultureInfo.InvariantCulture) + " B/s";
        }

        public static string FormatElapsedSeconds(long elapsedWaitMs)
        {
            long sec = elapsedWaitMs <= 0L ? 0L : elapsedWaitMs / 1000L;
            return sec.ToString(CultureInfo.InvariantCulture) + "s";
        }

        public static string FormatHudLine(PlaybackLoadingSnapshot snapshot)
        {
            if (snapshot.Stage == PlaybackLoadingStage.Idle || snapshot.Stage == PlaybackLoadingStage.Ready)
                return "";

            if (snapshot.Stage == PlaybackLoadingStage.Error)
            {
                string cat = SanitizeErrorText(snapshot.ErrorCategory);
                string det = SanitizeErrorText(snapshot.ErrorDetail);
                if (string.IsNullOrEmpty(cat) && string.IsNullOrEmpty(det))
                    ClassifyError(snapshot.ErrorCode, out cat, out det);
                if (string.IsNullOrEmpty(det)) return cat;
                if (string.IsNullOrEmpty(cat)) return det;
                return cat + " · " + det;
            }

            string stageLabel = GetStageLabel(snapshot.Stage);
            if (snapshot.IsPaused)
                return "已暂停 · " + stageLabel;

            string elapsed = FormatElapsedSeconds(snapshot.ElapsedWaitMs);
            bool showSpeed = snapshot.Stage != PlaybackLoadingStage.Connecting || snapshot.BytesPerSec > 0L;
            string speed = showSpeed ? FormatTransferSpeed(snapshot.BytesPerSec, snapshot.HasByteMeasurement) : "";
            if (string.IsNullOrEmpty(speed))
                return stageLabel + " · " + elapsed;
            return stageLabel + " · " + elapsed + " · " + speed;
        }

        /// <summary>
        /// Evaluates the active-flow stall watchdog:
        /// - Initial open stall limit: 60s; seek/rebuffer stall limit: 30s.
        /// - Paused state NEVER triggers stall timeout.
        /// - As long as media bytes continue arriving within the wait episode, the stall anchor
        ///   tracks the latest byte progress, extending the deadline while elapsed wait keeps counting.
        /// </summary>
        public static StallWatchdogResult EvaluateStallTimeout(
            bool isInitialOpen,
            bool isPaused,
            long waitStartMs,
            long stallAnchorMs,
            long lastByteProgressMs,
            bool hasByteProgressInWait,
            long nowMs,
            long initialLimitMs = InitialOpenStallTimeoutMs,
            long rebufferLimitMs = SeekRebufferStallTimeoutMs,
            long activeFlowWindowMs = ActiveFlowWindowMs)
        {
            long limitMs = isInitialOpen
                ? Math.Max(1000L, initialLimitMs)
                : Math.Max(1000L, rebufferLimitMs);
            long windowMs = Math.Max(500L, activeFlowWindowMs);
            long elapsedWaitMs = Math.Max(0L, nowMs - waitStartMs);

            if (isPaused)
            {
                return new StallWatchdogResult(
                    isTimedOut: false,
                    isTimeoutExtended: false,
                    isActivelyFlowing: false,
                    elapsedWaitMs: elapsedWaitMs,
                    stalledForMs: 0L,
                    remainingTimeoutMs: limitMs,
                    timeoutLimitMs: limitMs);
            }

            bool hasFlow = hasByteProgressInWait && lastByteProgressMs >= waitStartMs;
            long baseAnchor = Math.Max(waitStartMs, stallAnchorMs);
            long effectiveAnchor = hasFlow ? Math.Max(baseAnchor, lastByteProgressMs) : baseAnchor;
            long stalledForMs = Math.Max(0L, nowMs - effectiveAnchor);
            bool activelyFlowing = hasFlow && (nowMs - lastByteProgressMs) <= windowMs;
            bool timeoutExtended = hasFlow && elapsedWaitMs >= limitMs;
            bool timedOut = !activelyFlowing && stalledForMs >= limitMs;
            long remainingMs = Math.Max(0L, limitMs - stalledForMs);

            return new StallWatchdogResult(
                isTimedOut: timedOut,
                isTimeoutExtended: timeoutExtended,
                isActivelyFlowing: activelyFlowing,
                elapsedWaitMs: elapsedWaitMs,
                stalledForMs: stalledForMs,
                remainingTimeoutMs: remainingMs,
                timeoutLimitMs: limitMs);
        }

        /// <summary>
        /// Strips signed media URLs, query credentials, auth headers, and cookies from arbitrary text
        /// so sensitive strings are never displayed or logged.
        /// </summary>
        public static string SanitizeErrorText(string raw, int maxLength = 120)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string cleaned = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\u001f', ' ');
            cleaned = UrlPattern.Replace(cleaned, "[已隐藏地址]");
            cleaned = CookieHeaderPattern.Replace(cleaned, "$1=[已隐藏]");
            cleaned = QuotedSensitivePattern.Replace(cleaned, "$1=\"[已隐藏]\"");
            cleaned = AuthSchemePattern.Replace(cleaned, "$1 [已隐藏]");
            cleaned = SensitiveKeyValuePattern.Replace(cleaned, "$1=[已隐藏]");
            cleaned = MultiSpacePattern.Replace(cleaned, " ").Trim();
            if (maxLength > 8 && cleaned.Length > maxLength)
                cleaned = cleaned.Substring(0, maxLength - 1).TrimEnd() + "…";
            return cleaned;
        }

        public static void ClassifyError(string rawCodeOrMessage, out string category, out string detail)
        {
            string raw = rawCodeOrMessage ?? "";
            string upper = raw.ToUpperInvariant();

            if (upper.Contains("LOAD_TIMEOUT_INITIAL") || upper.Contains("等待视频首帧超时"))
            {
                category = "加载超时";
                detail = "连接媒体超时，请检查网络或重试";
                return;
            }
            if (upper.Contains("LOAD_TIMEOUT_REBUFFER"))
            {
                category = "缓冲超时";
                detail = "视频缓冲中断，请检查网络或重试";
                return;
            }

            if (TryExtractHttpStatus(upper, out int httpStatus))
            {
                ClassifyHttpStatus(httpStatus, out category, out detail);
                return;
            }

            if (upper.Contains("SSL") || upper.Contains("TLS") || upper.Contains("CERT") || upper.Contains("HANDSHAKE"))
            {
                category = "安全连接失败";
                detail = "HTTPS 证书或 TLS 握手失败，请检查服务器证书与时间";
                return;
            }
            if (upper.Contains("UNKNOWNHOST") || upper.Contains("DNS"))
            {
                category = "域名解析失败";
                detail = "无法解析服务器地址，请检查网络或服务器配置";
                return;
            }
            if (upper.Contains("CLEARTEXT"))
            {
                category = "明文连接受限";
                detail = "服务器未启用 HTTPS，当前网络策略拒绝明文连接";
                return;
            }
            if (upper.Contains("TIMEOUT") || upper.Contains("TIMED OUT") || upper.Contains("超时"))
            {
                category = "网络连接超时";
                detail = "服务器响应过慢，请检查网络后重试";
                return;
            }
            if (upper.Contains("CONNECT") || upper.Contains("NETWORK") || upper.Contains("NO_ROUTE"))
            {
                category = "网络连接失败";
                detail = "无法连接到媒体服务器，请检查地址与网络";
                return;
            }
            if (upper.Contains("DECOD") || upper.Contains("CODEC"))
            {
                category = "视频解码失败";
                detail = "设备不支持该视频编码或硬件解码异常";
                return;
            }
            if (upper.Contains("PARSING") || upper.Contains("UNSUPPORTED") || upper.Contains("MALFORMED"))
            {
                category = "媒体格式不支持";
                detail = "无法解析该视频封装或播放列表";
                return;
            }
            if (upper.Contains("AUDIO_TRACK"))
            {
                category = "音频输出异常";
                detail = "音频轨道初始化失败，请切换音轨或重试";
                return;
            }
            if (upper.Contains("DRM"))
            {
                category = "内容受版权保护";
                detail = "当前媒体需要 DRM 授权，暂不支持播放";
                return;
            }
            if (upper.Contains("SECURITY") || upper.Contains("NO_PERMISSION") || upper.Contains("PERMISSION"))
            {
                category = "访问受限";
                detail = "缺少读取该媒体文件的权限";
                return;
            }
            if (upper.Contains("FILE_NOT_FOUND"))
            {
                category = "文件不存在";
                detail = "媒体文件未找到或已被移除";
                return;
            }

            category = "播放失败";
            detail = "视频读取或解码失败，点播放重试";
        }

        static bool TryExtractHttpStatus(string upper, out int status)
        {
            status = 0;
            int idx = upper.IndexOf("HTTP_", StringComparison.Ordinal);
            if (idx < 0) idx = upper.IndexOf("HTTP ", StringComparison.Ordinal);
            if (idx < 0) return false;
            int pos = idx + 5;
            int end = pos;
            while (end < upper.Length && end - pos < 3 && char.IsDigit(upper[end])) end++;
            if (end - pos != 3) return false;
            return int.TryParse(upper.Substring(pos, 3), NumberStyles.Integer, CultureInfo.InvariantCulture, out status)
                   && status >= 400 && status <= 599;
        }

        static void ClassifyHttpStatus(int status, out string category, out string detail)
        {
            if (status == 401)
            {
                category = "认证已失效 (401)";
                detail = "账号凭据已过期或未授权，请重新登录";
            }
            else if (status == 403)
            {
                category = "无访问权限 (403)";
                detail = "播放链接已过期或无权限访问，请刷新重试";
            }
            else if (status == 404 || status == 410)
            {
                category = $"资源不存在 ({status})";
                detail = "媒体文件已被移除或链接已失效";
            }
            else if (status == 429)
            {
                category = "请求过于频繁 (429)";
                detail = "服务器正在限流，请稍后再试";
            }
            else if (status >= 500 && status < 600)
            {
                category = $"服务器异常 ({status})";
                detail = "媒体服务器暂时不可用，请稍后重试";
            }
            else
            {
                category = $"请求失败 (HTTP {status})";
                detail = "媒体服务器拒绝了当前播放请求";
            }
        }

        public static bool TryParseTelemetryJson(string json, out PlaybackLoadingSnapshot snapshot)
        {
            snapshot = PlaybackLoadingSnapshot.Idle;
            if (string.IsNullOrWhiteSpace(json)) return false;
            if (!SimpleJsonReader.TryParse(json, out object parsed) || !(parsed is Dictionary<string, object> obj))
                return false;

            PlaybackLoadingStage stage = ParseStage(SimpleJsonReader.GetString(obj, "stage"));
            long elapsedMs = SimpleJsonReader.GetLong(obj, "elapsedMs", 0L);
            long bytesPerSec = SimpleJsonReader.GetLong(obj, "bytesPerSec", 0L);
            long totalBytes = SimpleJsonReader.GetLong(obj, "totalBytes", 0L);
            long lastByteMs = SimpleJsonReader.GetLong(obj, "lastByteMs", -1L);
            long lastByteAgoMs = SimpleJsonReader.GetLong(obj, "lastByteAgoMs", -1L);
            bool hasSpeed = SimpleJsonReader.GetBool(obj, "hasSpeed", false);
            bool rebuffer = SimpleJsonReader.GetBool(obj, "rebuffer", false);
            bool paused = SimpleJsonReader.GetBool(obj, "paused", false);
            bool extended = SimpleJsonReader.GetBool(obj, "extended", false);
            long remainingMs = SimpleJsonReader.GetLong(obj, "remainingMs", 0L);
            string errCode = SanitizeErrorText(SimpleJsonReader.GetString(obj, "errCode"), 80);
            string errCat = SanitizeErrorText(SimpleJsonReader.GetString(obj, "errCat"), 60);
            string errDetail = SanitizeErrorText(SimpleJsonReader.GetString(obj, "errDetail"), 120);

            if (stage == PlaybackLoadingStage.Error && string.IsNullOrEmpty(errCat) && string.IsNullOrEmpty(errDetail))
                ClassifyError(errCode, out errCat, out errDetail);

            snapshot = new PlaybackLoadingSnapshot(
                stage: stage,
                elapsedWaitMs: elapsedMs,
                bytesPerSec: bytesPerSec,
                totalMediaBytes: totalBytes,
                lastByteProgressMs: lastByteMs,
                lastByteAgoMs: lastByteAgoMs,
                hasByteMeasurement: hasSpeed,
                isSeekOrRebuffer: rebuffer,
                isPaused: paused,
                timeoutExtended: extended,
                remainingTimeoutMs: remainingMs,
                errorCode: errCode,
                errorCategory: errCat,
                errorDetail: errDetail);
            return true;
        }
    }

    /// <summary>
    /// Minimal dependency-free RFC 8259 JSON parser for pure .NET Standard 2.1 rules modules
    /// shared between Unity and PlaybackRules.Tests.
    /// </summary>
    internal static class SimpleJsonReader
    {
        const int MaxDepth = 32;

        public static bool TryParse(string json, out object value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(json)) return false;
            int idx = 0;
            if (!TryReadValue(json, ref idx, 0, out value)) return false;
            SkipWhitespace(json, ref idx);
            return idx == json.Length;
        }

        public static string GetString(Dictionary<string, object> obj, string key, string fallback = "")
        {
            if (obj == null || !obj.TryGetValue(key, out object v) || v == null) return fallback;
            return v is string s ? s : Convert.ToString(v, CultureInfo.InvariantCulture) ?? fallback;
        }

        public static long GetLong(Dictionary<string, object> obj, string key, long fallback = 0L)
        {
            if (obj == null || !obj.TryGetValue(key, out object v) || v == null) return fallback;
            if (v is long l) return l;
            if (v is double d && !double.IsNaN(d) && !double.IsInfinity(d))
                return d > long.MaxValue ? long.MaxValue : d < long.MinValue ? long.MinValue : (long)d;
            if (v is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                return parsed;
            return fallback;
        }

        public static int GetInt(Dictionary<string, object> obj, string key, int fallback = 0)
        {
            long l = GetLong(obj, key, fallback);
            if (l > int.MaxValue) return int.MaxValue;
            if (l < int.MinValue) return int.MinValue;
            return (int)l;
        }

        public static bool GetBool(Dictionary<string, object> obj, string key, bool fallback = false)
        {
            if (obj == null || !obj.TryGetValue(key, out object v) || v == null) return fallback;
            if (v is bool b) return b;
            if (v is string s && bool.TryParse(s, out bool parsed)) return parsed;
            return fallback;
        }

        public static Dictionary<string, object> GetObject(Dictionary<string, object> obj, string key)
        {
            if (obj == null || !obj.TryGetValue(key, out object v)) return null;
            return v as Dictionary<string, object>;
        }

        public static List<object> GetArray(Dictionary<string, object> obj, string key)
        {
            if (obj == null || !obj.TryGetValue(key, out object v)) return null;
            return v as List<object>;
        }

        static void SkipWhitespace(string s, ref int idx)
        {
            while (idx < s.Length)
            {
                char c = s[idx];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') idx++;
                else break;
            }
        }

        static bool TryReadValue(string s, ref int idx, int depth, out object value)
        {
            value = null;
            if (depth > MaxDepth) return false;
            SkipWhitespace(s, ref idx);
            if (idx >= s.Length) return false;

            char c = s[idx];
            if (c == '{') return TryReadObject(s, ref idx, depth + 1, out value);
            if (c == '[') return TryReadArray(s, ref idx, depth + 1, out value);
            if (c == '"')
            {
                if (!TryReadString(s, ref idx, out string str)) return false;
                value = str;
                return true;
            }
            if (c == 't')
            {
                if (idx + 4 <= s.Length && string.CompareOrdinal(s, idx, "true", 0, 4) == 0)
                {
                    idx += 4;
                    value = true;
                    return true;
                }
                return false;
            }
            if (c == 'f')
            {
                if (idx + 5 <= s.Length && string.CompareOrdinal(s, idx, "false", 0, 5) == 0)
                {
                    idx += 5;
                    value = false;
                    return true;
                }
                return false;
            }
            if (c == 'n')
            {
                if (idx + 4 <= s.Length && string.CompareOrdinal(s, idx, "null", 0, 4) == 0)
                {
                    idx += 4;
                    value = null;
                    return true;
                }
                return false;
            }
            if (c == '-' || (c >= '0' && c <= '9'))
                return TryReadNumber(s, ref idx, out value);
            return false;
        }

        static bool TryReadObject(string s, ref int idx, int depth, out object result)
        {
            result = null;
            idx++; // '{'
            var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            SkipWhitespace(s, ref idx);
            if (idx < s.Length && s[idx] == '}')
            {
                idx++;
                result = dict;
                return true;
            }
            while (idx < s.Length)
            {
                SkipWhitespace(s, ref idx);
                if (idx >= s.Length || s[idx] != '"') return false;
                if (!TryReadString(s, ref idx, out string key)) return false;
                SkipWhitespace(s, ref idx);
                if (idx >= s.Length || s[idx] != ':') return false;
                idx++;
                if (!TryReadValue(s, ref idx, depth, out object val)) return false;
                dict[key] = val;
                SkipWhitespace(s, ref idx);
                if (idx >= s.Length) return false;
                if (s[idx] == '}')
                {
                    idx++;
                    result = dict;
                    return true;
                }
                if (s[idx] != ',') return false;
                idx++;
            }
            return false;
        }

        static bool TryReadArray(string s, ref int idx, int depth, out object result)
        {
            result = null;
            idx++; // '['
            var list = new List<object>();
            SkipWhitespace(s, ref idx);
            if (idx < s.Length && s[idx] == ']')
            {
                idx++;
                result = list;
                return true;
            }
            while (idx < s.Length)
            {
                if (!TryReadValue(s, ref idx, depth, out object elem)) return false;
                list.Add(elem);
                SkipWhitespace(s, ref idx);
                if (idx >= s.Length) return false;
                if (s[idx] == ']')
                {
                    idx++;
                    result = list;
                    return true;
                }
                if (s[idx] != ',') return false;
                idx++;
            }
            return false;
        }

        static bool TryReadString(string s, ref int idx, out string result)
        {
            result = "";
            idx++; // opening '"'
            var sb = new StringBuilder();
            while (idx < s.Length)
            {
                char c = s[idx++];
                if (c == '"')
                {
                    result = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    if (idx >= s.Length) return false;
                    char esc = s[idx++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (idx + 4 > s.Length) return false;
                            if (!int.TryParse(s.Substring(idx, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int codeUnit))
                                return false;
                            idx += 4;
                            sb.Append((char)codeUnit);
                            break;
                        default:
                            return false;
                    }
                }
                else
                {
                    if (c < 0x20) return false;
                    sb.Append(c);
                }
            }
            return false;
        }

        static bool TryReadNumber(string s, ref int idx, out object value)
        {
            value = null;
            int start = idx;
            if (s[idx] == '-') idx++;
            if (idx >= s.Length || !char.IsDigit(s[idx])) return false;
            if (s[idx] == '0') idx++;
            else while (idx < s.Length && char.IsDigit(s[idx])) idx++;

            bool isFloat = false;
            if (idx < s.Length && s[idx] == '.')
            {
                isFloat = true;
                idx++;
                if (idx >= s.Length || !char.IsDigit(s[idx])) return false;
                while (idx < s.Length && char.IsDigit(s[idx])) idx++;
            }
            if (idx < s.Length && (s[idx] == 'e' || s[idx] == 'E'))
            {
                isFloat = true;
                idx++;
                if (idx < s.Length && (s[idx] == '+' || s[idx] == '-')) idx++;
                if (idx >= s.Length || !char.IsDigit(s[idx])) return false;
                while (idx < s.Length && char.IsDigit(s[idx])) idx++;
            }

            string token = s.Substring(start, idx - start);
            if (!isFloat && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
            {
                value = l;
                return true;
            }
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                value = d;
                return true;
            }
            return false;
        }
    }
}
