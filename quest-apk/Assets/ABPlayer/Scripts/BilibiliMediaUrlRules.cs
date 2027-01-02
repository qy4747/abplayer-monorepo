using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    /// <summary>
    /// Pure C# rules for validating and prioritizing Bilibili CDN / edge / PCDN media URLs.
    /// Allows official Bilibili CDN domains as well as third-party HTTPS edge mirrors returned
    /// by api.bilibili.com (e.g. *.edge.mountaintoys.cn), while strictly blocking SSRF targets
    /// (loopback, IP literals, private/local hostnames, embedded credentials, non-HTTPS unknown hosts)
    /// and demoting unreliable PCDN nodes behind faster CDN/edge routes.
    /// </summary>
    public static class BilibiliMediaUrlRules
    {
        static readonly string[] OfficialCdnHostSuffixes =
        {
            "bilivideo.com",
            "bilivideo.cn",
            "bilivideo.net",
            "biliapi.net",
            "hdslb.com",
            "akamaized.net",
            "upos-hz-mirrorakam.akamaized.com"
        };

        static readonly string[] KnownMediaHostSuffixes =
        {
            "bilivideo.com",
            "bilivideo.cn",
            "bilivideo.net",
            "biliapi.net",
            "hdslb.com",
            "akamaized.net",
            "upos-hz-mirrorakam.akamaized.com",
            "szbdyd.com",
            "bilibili.com",
            "mountaintoys.cn"
        };

        static readonly string[] BlockedLocalHostSuffixes =
        {
            "localhost",
            "invalid",
            "local",
            "internal",
            "lan",
            "home",
            "home.arpa",
            "corp",
            "localdomain"
        };

        // Bilibili PCDN hosts encode the peer IPv4 address as "xy<a-d>xy.<domain>"
        // (both *.mcdn.bilivideo.cn and *.edge.mountaintoys.cn:8082).
        static readonly Regex PcdnXyHostRe = new(
            @"^xy\d{1,3}x\d{1,3}x\d{1,3}x\d{1,3}xy\.",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static bool MatchesAnySuffix(string host, string[] suffixes)
        {
            for (int i = 0; i < suffixes.Length; i++)
            {
                string suffix = suffixes[i];
                if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public static bool IsAllowedMediaUrl(string rawUrl, string previewOrigin = null)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return false;
            bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            bool isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
            if (!isHttps && !isHttp) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

            string host = (uri.Host ?? "").Trim().ToLowerInvariant();
            if (host.Length == 0) return false;

            if (!string.IsNullOrEmpty(previewOrigin) &&
                (host == "127.0.0.1" || host == "localhost" || host == "::1" ||
                 string.Equals(uri.GetLeftPart(UriPartial.Authority), previewOrigin, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (MatchesAnySuffix(host, KnownMediaHostSuffixes))
                return true;

            // Accept new third-party Bilibili HTTPS edge CDNs returned by api.bilibili.com
            // while strictly rejecting plaintext HTTP, raw IP literals, and local/internal hosts.
            if (!isHttps) return false;
            if (uri.HostNameType != UriHostNameType.Dns) return false;
            if (host.IndexOf('.') <= 0 || host[0] == '.' || host[host.Length - 1] == '.') return false;
            if (MatchesAnySuffix(host, BlockedLocalHostSuffixes)) return false;
            return true;
        }

        public static bool IsPcdnMediaUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
                return false;
            string host = (uri.Host ?? "").Trim().ToLowerInvariant();
            if (host.Length == 0) return false;
            return host.IndexOf("mcdn.bilivideo.", StringComparison.Ordinal) >= 0 ||
                   host == "szbdyd.com" ||
                   host.EndsWith(".szbdyd.com", StringComparison.Ordinal) ||
                   host.IndexOf(".pcdn.", StringComparison.Ordinal) >= 0 ||
                   PcdnXyHostRe.IsMatch(host);
        }

        /// <summary>
        /// 0 = official regular Bilibili CDN (upos/cn-*/akamaized/hdslb, non-PCDN),
        /// 1 = third-party HTTPS edge CDN (e.g. b-*.edge.mountaintoys.cn),
        /// 2 = PCDN nodes (mcdn.bilivideo.*, szbdyd.com, *.pcdn.*, xy*xy.*).
        /// </summary>
        public static int MediaHostPriorityTier(string url)
        {
            if (IsPcdnMediaUrl(url)) return 2;
            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            {
                string host = (uri.Host ?? "").Trim().ToLowerInvariant();
                if (MatchesAnySuffix(host, OfficialCdnHostSuffixes))
                    return 0;
            }
            return 1;
        }

        public static List<string> FilterAndOrderMediaUrls(IEnumerable<string> rawUrls, string previewOrigin = null)
        {
            var unique = new List<string>();
            if (rawUrls == null) return unique;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in rawUrls)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string trimmed = raw.Trim();
                if (IsAllowedMediaUrl(trimmed, previewOrigin) && seen.Add(trimmed))
                    unique.Add(trimmed);
            }
            if (unique.Count <= 1) return unique;

            var tier0 = new List<string>(unique.Count);
            var tier1 = new List<string>(unique.Count);
            var tier2 = new List<string>(unique.Count);
            for (int i = 0; i < unique.Count; i++)
            {
                switch (MediaHostPriorityTier(unique[i]))
                {
                    case 0: tier0.Add(unique[i]); break;
                    case 1: tier1.Add(unique[i]); break;
                    default: tier2.Add(unique[i]); break;
                }
            }
            var ordered = new List<string>(unique.Count);
            ordered.AddRange(tier0);
            ordered.AddRange(tier1);
            ordered.AddRange(tier2);
            return ordered;
        }

        /// <summary>
        /// Ranks a Bilibili DASH audio track candidate. Returns -1 for unsupported codecs
        /// (e.g. Dolby AC-4, or Dolby/FLAC when FFmpeg audio fallback is disabled).
        /// With bundled FFmpeg + 5.1/7.1 SpatialDsp (allowSurroundHiRes = true):
        ///   Dolby E-AC-3/AC-3 (10) > Hi-Res FLAC (8) > Multi-ch AAC (6) > Stereo AAC (5) > Unspecified AAC (4) > Mono AAC (3).
        /// Without FFmpeg fallback (allowSurroundHiRes = false):
        ///   Standard AAC / implicit audio/mp4 only; Dolby &amp; FLAC are excluded (-1).
        /// </summary>
        public static int RankDashAudioCandidate(string codecs, string mimeType, int channels, bool allowSurroundHiRes)
        {
            string cLow = (codecs ?? "").Trim().ToLowerInvariant();
            string mLow = (mimeType ?? "").Trim().ToLowerInvariant();
            if (cLow == "ac-4" || cLow.StartsWith("ac-4.", StringComparison.Ordinal) || cLow == "ac4"
                || mLow.IndexOf("ac-4", StringComparison.Ordinal) >= 0 || mLow.IndexOf("ac4", StringComparison.Ordinal) >= 0)
            {
                return -1;
            }

            bool isDolby = cLow == "ec-3" || cLow.StartsWith("ec-3.", StringComparison.Ordinal)
                || cLow == "ec+3"
                || cLow == "ac-3" || cLow.StartsWith("ac-3.", StringComparison.Ordinal)
                || cLow == "mp4a.a5" || cLow.StartsWith("mp4a.a5.", StringComparison.Ordinal)
                || cLow == "mp4a.a6" || cLow.StartsWith("mp4a.a6.", StringComparison.Ordinal)
                || mLow.IndexOf("eac3", StringComparison.Ordinal) >= 0
                || mLow.IndexOf("ec-3", StringComparison.Ordinal) >= 0
                || mLow.IndexOf("ac-3", StringComparison.Ordinal) >= 0
                || mLow.IndexOf("ac3", StringComparison.Ordinal) >= 0;
            bool isFlac = cLow == "flac" || cLow.StartsWith("flac.", StringComparison.Ordinal)
                || mLow.IndexOf("flac", StringComparison.Ordinal) >= 0;
            bool isAac = cLow == "aac" || cLow == "mp4a" || cLow == "mp4a.40"
                || (cLow.StartsWith("mp4a.40.", StringComparison.Ordinal) && cLow != "mp4a.40.34");
            bool implicitMp4 = cLow.Length == 0 && mLow.IndexOf("audio/mp4", StringComparison.Ordinal) >= 0;

            if (!allowSurroundHiRes)
            {
                if (isDolby || isFlac) return -1;
                if (isAac) return channels == 2 ? 4 : channels == 0 ? 3 : channels == 1 ? 2 : 1;
                if (implicitMp4) return channels == 2 ? 3 : channels == 0 ? 2 : 1;
                return 0;
            }

            if (isDolby) return 10;
            if (isFlac) return 8;
            if (isAac) return channels > 2 ? 6 : channels == 2 ? 5 : channels == 1 ? 3 : 4;
            if (implicitMp4) return 2;
            return 1;
        }

        public static bool IsSurroundOrHiResAudio(string codecs, string mimeType)
        {
            return RankDashAudioCandidate(codecs, mimeType, 0, allowSurroundHiRes: true) >= 8;
        }
    }
}
