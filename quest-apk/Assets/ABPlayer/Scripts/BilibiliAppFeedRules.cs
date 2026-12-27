using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ABPlayer
{
    public readonly struct BilibiliAppCardMetrics
    {
        public readonly long Views;
        public readonly string ViewsText;
        public readonly long Danmaku;
        public readonly string DanmakuText;

        public BilibiliAppCardMetrics(long views, string viewsText, long danmaku, string danmakuText)
        {
            Views = views;
            ViewsText = viewsText ?? "";
            Danmaku = danmaku;
            DanmakuText = danmakuText ?? "";
        }
    }

    /// <summary>
    /// Pure-logic rules for Bilibili TV/HD QR login, mobile App recommendation feed
    /// (app.bilibili.com/x/v2/feed/index), and Web V8 recommendation feed fallback.
    /// Zero UnityEngine / JSON dependencies so PlaybackRules.Tests exercises every path directly.
    /// </summary>
    public static class BilibiliAppFeedRules
    {
        // Android HD / TV client credentials matching Bilibili passport-tv-login & app feed signing.
        public const string AppKey = "dfca71928277209b";
        public const string AppSec = "b5475a8825547a4fc26c7d518eaaa02e";

        public const string AppUserAgent =
            "Mozilla/5.0 BiliDroid/2.0.1 (bbcallen@gmail.com) os/android model/android_hd " +
            "mobi_app/android_hd build/2001100 channel/master innerVer/2001100 osVer/15 network/2";

        public const string AppStatistics =
            "{\"appId\":1,\"platform\":3,\"version\":\"8.43.0\",\"abtest\":\"\"}";

        public const string DefaultFingerprintHex =
            "1111111111111111111111111111111111111111111111111111111111111111";

        public const string TvQrKeyPrefix = "tv:";
        public const string InternalTokenDomain = "__abp_app_token__";
        public const string InternalAccessKeyName = "__abp_access_key";
        public const string InternalRefreshTokenName = "__abp_refresh_token";
        public const string WebRecommendLocation = "1430650";

        const long BvXorCode = 23442827791579L;
        const long BvMaxAid = 1L << 51;
        const int BvBase = 58;
        const string BvAlphabet = "FcwAPNKTMug3GV5Lj7EJnHpWsx4tb8haYeviqBz6rkCy12mUSDQX9RdoZf";
        const string AuroraEidKey = "ad1va46a7lza";

        public static bool IsInternalTokenCookie(string name, string domain)
        {
            if (!string.IsNullOrEmpty(name) && name.StartsWith("__abp_", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(domain) && domain.StartsWith("__abp_", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        public static bool IsTvQrKey(string qrKey, out string authCode)
        {
            authCode = "";
            if (string.IsNullOrWhiteSpace(qrKey)) return false;
            if (!qrKey.StartsWith(TvQrKeyPrefix, StringComparison.Ordinal)) return false;
            string raw = qrKey.Substring(TvQrKeyPrefix.Length).Trim();
            if (raw.Length == 0) return false;
            authCode = raw;
            return true;
        }

        public static string FormatTvQrKey(string authCode) =>
            string.IsNullOrWhiteSpace(authCode) ? "" : TvQrKeyPrefix + authCode.Trim();

        /// <summary>
        /// Maps top-level /x/passport-tv-login/qrcode/poll codes to BilibiliQrPollResult statuses.
        /// </summary>
        public static string ClassifyTvQrPollCode(int apiCode) => apiCode switch
        {
            0 => "confirmed",
            86039 => "waiting",
            86090 => "scanned",
            86038 => "expired",
            _ => "other"
        };

        /// <summary>
        /// Computes cooldown seconds before retrying app.bilibili.com/x/v2/feed/index after a failure.
        /// Explicit token revocation (-101/-2/-3) pauses for 10 minutes (reset immediately on re-login);
        /// transient transport/server failures back off for 2 minutes after 2 consecutive misses.
        /// </summary>
        public static float ComputeAppFeedBackoffSeconds(long httpCode, int apiCode, int consecutiveFailures)
        {
            if (apiCode == -101 || apiCode == -2 || apiCode == -3)
                return 600f;
            if (httpCode == 401 || httpCode == 403)
                return 300f;
            return consecutiveFailures >= 2 ? 120f : 0f;
        }

        /// <summary>
        /// Signs Bilibili App/TV API parameters with appkey + ts + lowercase MD5(sortedEncodedQuery + AppSec).
        /// Returns the ready-to-send RFC 3986 encoded query/form string including "&amp;sign=...".
        /// </summary>
        public static string SignAppParams(
            IDictionary<string, string> parameters,
            long unixSeconds,
            out string sign,
            string appKey = AppKey,
            string appSec = AppSec)
        {
            var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (parameters != null)
            {
                foreach (var kv in parameters)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (string.Equals(kv.Key, "sign", StringComparison.Ordinal)) continue;
                    sorted[kv.Key] = kv.Value ?? "";
                }
            }
            sorted["appkey"] = string.IsNullOrEmpty(appKey) ? AppKey : appKey;
            sorted["ts"] = Math.Max(0L, unixSeconds).ToString(CultureInfo.InvariantCulture);

            string encodedQuery = BilibiliWbiSigner.BuildEncodedQuery(sorted, filterWbiChars: false);
            sign = BilibiliWbiSigner.ComputeMd5HexLower(encodedQuery + (appSec ?? AppSec));
            return encodedQuery + "&sign=" + sign;
        }

        public static Dictionary<string, string> BuildTvQrAuthCodeParams() =>
            new(StringComparer.Ordinal)
            {
                ["local_id"] = "0",
                ["platform"] = "android",
                ["mobi_app"] = "android_hd"
            };

        public static Dictionary<string, string> BuildTvQrPollParams(string authCode) =>
            new(StringComparer.Ordinal)
            {
                ["auth_code"] = (authCode ?? "").Trim(),
                ["local_id"] = "0"
            };

        /// <summary>
        /// Converts a positive Bilibili archive aid into its canonical BV1... identifier.
        /// </summary>
        public static string AvToBvid(long aid)
        {
            if (aid <= 0L || aid >= BvMaxAid) return "";
            char[] chars = { 'B', 'V', '1', '0', '0', '0', '0', '0', '0', '0', '0', '0' };
            int idx = chars.Length - 1;
            long tmp = (BvMaxAid | aid) ^ BvXorCode;
            while (tmp > 0L && idx >= 3)
            {
                chars[idx--] = BvAlphabet[(int)(tmp % BvBase)];
                tmp /= BvBase;
            }
            (chars[3], chars[9]) = (chars[9], chars[3]);
            (chars[4], chars[7]) = (chars[7], chars[4]);
            return new string(chars);
        }

        public static bool TryExtractSpaceMid(string uri, out long mid)
        {
            mid = 0L;
            if (string.IsNullOrWhiteSpace(uri)) return false;
            const string marker = "space/";
            int idx = uri.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;
            int start = idx + marker.Length;
            int end = start;
            while (end < uri.Length && char.IsDigit(uri[end])) end++;
            if (end <= start) return false;
            return long.TryParse(uri.Substring(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out mid) && mid > 0L;
        }

        /// <summary>
        /// Derives a stable 37-char Bilibili App buvid ("XY" + md5[2] + md5[12] + md5[22] + md5)
        /// from a persistent visitor seed (such as buvid3).
        /// </summary>
        public static string GenerateAppBuvid(string seed)
        {
            string normalized = string.IsNullOrWhiteSpace(seed) ? "abplayer-default-buvid" : seed.Trim();
            string md5Upper = BilibiliWbiSigner.ComputeMd5HexLower(normalized).ToUpperInvariant();
            if (md5Upper.Length < 32) return "XY00000000000000000000000000000000000";
            return string.Concat("XY", md5Upper[2], md5Upper[12], md5Upper[22], md5Upper);
        }

        public static string GenerateAuroraEid(long mid)
        {
            if (mid <= 0L) return "";
            byte[] midBytes = Encoding.ASCII.GetBytes(mid.ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < midBytes.Length; i++)
                midBytes[i] = (byte)(midBytes[i] ^ (byte)AuroraEidKey[i % AuroraEidKey.Length]);
            return Convert.ToBase64String(midBytes).TrimEnd('=');
        }

        public static string GenerateTraceId(long unixSeconds, string randomHex24)
        {
            var sb = new StringBuilder(32);
            if (!string.IsNullOrEmpty(randomHex24))
            {
                for (int i = 0; i < randomHex24.Length && sb.Length < 24; i++)
                {
                    char c = char.ToLowerInvariant(randomHex24[i]);
                    if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))
                        sb.Append(c);
                }
            }
            while (sb.Length < 24) sb.Append('0');
            string tsHex = ((uint)(unixSeconds & 0xFFFFFFFFL)).ToString("x8", CultureInfo.InvariantCulture);
            sb.Append(tsHex);
            string id32 = sb.ToString();
            return id32 + ":" + id32.Substring(16, 16) + ":0:0";
        }

        public static Dictionary<string, string> BuildAppRecommendParams(int pageNum, string accessKey)
        {
            int idx = pageNum <= 1 ? 0 : pageNum - 1;
            var q = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["build"] = "8430300",
                ["c_locale"] = "zh_CN",
                ["channel"] = "master",
                ["column"] = "2",
                ["device"] = "phone",
                ["device_name"] = "android",
                ["device_type"] = "0",
                ["disable_rcmd"] = "0",
                ["flush"] = "8",
                ["fnval"] = "976",
                ["fnver"] = "0",
                ["force_host"] = "2",
                ["fourk"] = "1",
                ["guidance"] = "1",
                ["https_url_req"] = "1",
                ["idx"] = idx.ToString(CultureInfo.InvariantCulture),
                ["mobi_app"] = "android_i",
                ["network"] = "wifi",
                ["platform"] = "android",
                ["player_net"] = "1",
                ["pull"] = idx == 0 ? "true" : "false",
                ["qn"] = "32",
                ["recsys_mode"] = "0",
                ["s_locale"] = "zh_CN",
                ["splash_id"] = "",
                ["statistics"] = AppStatistics,
                ["voice_balance"] = "0"
            };
            if (!string.IsNullOrWhiteSpace(accessKey))
                q["access_key"] = accessKey.Trim();
            return q;
        }

        public static Dictionary<string, string> BuildAppRecommendHeaders(
            string buvid,
            long mid,
            string sessionId,
            string traceId)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["buvid"] = string.IsNullOrWhiteSpace(buvid) ? GenerateAppBuvid("") : buvid.Trim(),
                ["fp_local"] = DefaultFingerprintHex,
                ["fp_remote"] = DefaultFingerprintHex,
                ["session_id"] = string.IsNullOrWhiteSpace(sessionId) ? "11111111" : sessionId.Trim(),
                ["env"] = "prod",
                ["app-key"] = "android_hd",
                ["x-bili-trace-id"] = string.IsNullOrWhiteSpace(traceId) ? GenerateTraceId(0L, "") : traceId.Trim(),
                ["bili-http-engine"] = "cronet"
            };
            if (mid > 0L)
            {
                headers["x-bili-mid"] = mid.ToString(CultureInfo.InvariantCulture);
                string auroraEid = GenerateAuroraEid(mid);
                if (!string.IsNullOrEmpty(auroraEid))
                    headers["x-bili-aurora-eid"] = auroraEid;
            }
            return headers;
        }

        /// <summary>
        /// Filters out ads, live rooms, banners, bangumi promo cards, and unplayable items
        /// from app.bilibili.com/x/v2/feed/index so only playable UGC videos enter the catalog.
        /// </summary>
        public static bool ShouldKeepAppRecommendCard(string cardGoto, string gotoKind, bool hasAdInfo, int canPlay)
        {
            if (hasAdInfo || canPlay != 1) return false;
            string cg = (cardGoto ?? "").Trim();
            string gk = (gotoKind ?? "").Trim();
            if (string.Equals(cg, "ad_av", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cg, "ad_web_s", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cg, "ad_player", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cg, "ad_inline_av", StringComparison.OrdinalIgnoreCase))
                return false;
            if (cg.Length > 0)
                return string.Equals(cg, "av", StringComparison.OrdinalIgnoreCase);
            return string.Equals(gk, "av", StringComparison.OrdinalIgnoreCase);
        }

        public static BilibiliAppCardMetrics ParseAppCardMetrics(
            string leftText1,
            int leftIcon1,
            string leftDesc1,
            string leftText2,
            int leftIcon2,
            string leftDesc2)
        {
            long views = -1L;
            string viewsText = "";
            string t1 = (leftText1 ?? "").Trim();
            string d1 = leftDesc1 ?? "";
            bool isViews1 = t1.Length > 0 &&
                            (leftIcon1 <= 0 || leftIcon1 == 1 || d1.Contains("观看", StringComparison.Ordinal) || d1.Contains("播放", StringComparison.Ordinal));
            if (isViews1)
            {
                if (BilibiliStatsRules.TryParseCount(t1, out long parsedViews))
                    views = parsedViews;
                else if (t1 != "-" && t1 != "--")
                    viewsText = t1;
            }

            long danmaku = -1L;
            string danmakuText = "";
            string t2 = (leftText2 ?? "").Trim();
            string d2 = leftDesc2 ?? "";
            bool isDanmaku2 = t2.Length > 0 &&
                              (leftIcon2 <= 0 || leftIcon2 == 3 || d2.Contains("弹幕", StringComparison.Ordinal));
            if (isDanmaku2)
            {
                if (BilibiliStatsRules.TryParseCount(t2, out long parsedDm))
                    danmaku = parsedDm;
                else if (t2 != "-" && t2 != "--")
                    danmakuText = t2;
            }

            return new BilibiliAppCardMetrics(views, viewsText, danmaku, danmakuText);
        }

        public static Dictionary<string, string> BuildWebRecommendParams(
            int pageNum,
            int freshIdx,
            IReadOnlyList<long> recentAids)
        {
            int safeFresh = Math.Max(1, freshIdx);
            int safeRow = Math.Max(1, pageNum);
            string freshStr = safeFresh.ToString(CultureInfo.InvariantCulture);
            var q = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["version"] = "1",
                ["feed_version"] = "V8",
                ["homepage_ver"] = "1",
                ["ps"] = "16",
                ["fresh_type"] = "4",
                ["fresh_idx"] = freshStr,
                ["fresh_idx_1h"] = freshStr,
                ["brush"] = freshStr,
                ["fetch_row"] = safeRow.ToString(CultureInfo.InvariantCulture),
                ["y_num"] = "4",
                ["web_location"] = WebRecommendLocation
            };
            string showList = FormatLastShowList(recentAids, 20);
            if (!string.IsNullOrEmpty(showList))
                q["last_showlist"] = showList;
            return q;
        }

        public static string FormatLastShowList(IReadOnlyList<long> recentAids, int maxItems = 20)
        {
            if (recentAids == null || recentAids.Count == 0 || maxItems <= 0) return "";
            var sb = new StringBuilder();
            int start = Math.Max(0, recentAids.Count - maxItems);
            for (int i = start; i < recentAids.Count; i++)
            {
                long aid = recentAids[i];
                if (aid <= 0L) continue;
                if (sb.Length > 0) sb.Append('_');
                sb.Append("av_").Append(aid.ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static void AppendRecentAids(List<long> ring, IEnumerable<long> incoming, int maxCount = 24)
        {
            if (ring == null || incoming == null || maxCount <= 0) return;
            foreach (long aid in incoming)
            {
                if (aid <= 0L) continue;
                int existing = ring.IndexOf(aid);
                if (existing >= 0) ring.RemoveAt(existing);
                ring.Add(aid);
            }
            int overflow = ring.Count - maxCount;
            if (overflow > 0)
                ring.RemoveRange(0, overflow);
        }
    }
}
