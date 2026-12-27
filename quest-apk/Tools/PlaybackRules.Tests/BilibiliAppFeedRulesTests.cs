using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace ABPlayer.Tests
{
    public sealed class BilibiliAppFeedRulesTests
    {
        [Fact]
        public void SignAppParams_SortsRfc3986EncodesAndComputesExpectedMd5()
        {
            var input = new Dictionary<string, string>
            {
                ["z_note"] = "hello world~",
                ["a_param"] = "1",
                ["sign"] = "stale_signature_must_be_stripped"
            };
            string query = BilibiliAppFeedRules.SignAppParams(input, 1700000000L, out string sign);

            const string expectedUnsigned =
                "a_param=1&appkey=" + BilibiliAppFeedRules.AppKey +
                "&ts=1700000000&z_note=hello%20world~";
            using var md5 = MD5.Create();
            byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(expectedUnsigned + BilibiliAppFeedRules.AppSec));
            string expectedSign = Convert.ToHexString(hash).ToLowerInvariant();

            Assert.Equal(expectedSign, sign);
            Assert.Equal(expectedUnsigned + "&sign=" + expectedSign, query);
            Assert.DoesNotContain("+", query);
            Assert.DoesNotContain("stale_signature", query);
        }

        [Theory]
        [InlineData(170001L, "BV17x411w7KC")]
        [InlineData(117834004828502L, "BV1U5USzdE7T")]
        [InlineData(0L, "")]
        [InlineData(-5L, "")]
        [InlineData(1L << 51, "")]
        public void AvToBvid_MatchesCanonicalBilibiliMapping(long aid, string expected)
        {
            Assert.Equal(expected, BilibiliAppFeedRules.AvToBvid(aid));
        }

        [Theory]
        [InlineData("bilibili://space/384697497", true, 384697497L)]
        [InlineData("https://space.bilibili.com/space/9527001?from=app", true, 9527001L)]
        [InlineData("bilibili://video/12345", false, 0L)]
        [InlineData("", false, 0L)]
        public void TryExtractSpaceMid_ParsesValidSpaceUris(string uri, bool ok, long expectedMid)
        {
            Assert.Equal(ok, BilibiliAppFeedRules.TryExtractSpaceMid(uri, out long actualMid));
            Assert.Equal(expectedMid, actualMid);
        }

        [Fact]
        public void GenerateAppBuvid_IsDeterministic37CharXyFormat()
        {
            string b1 = BilibiliAppFeedRules.GenerateAppBuvid("ABC-123-infoc");
            string b2 = BilibiliAppFeedRules.GenerateAppBuvid("ABC-123-infoc");
            string b3 = BilibiliAppFeedRules.GenerateAppBuvid("DEF-456-infoc");

            Assert.Equal(b1, b2);
            Assert.NotEqual(b1, b3);
            Assert.StartsWith("XY", b1, StringComparison.Ordinal);
            Assert.Equal(37, b1.Length);
        }

        [Fact]
        public void GenerateAuroraEidAndTraceId_FormatCorrectly()
        {
            Assert.Equal("", BilibiliAppFeedRules.GenerateAuroraEid(0L));
            string eid = BilibiliAppFeedRules.GenerateAuroraEid(9527001L);
            byte[] expectedXor = Encoding.ASCII.GetBytes("9527001");
            const string xorKey = "ad1va46a7lza";
            for (int i = 0; i < expectedXor.Length; i++)
                expectedXor[i] = (byte)(expectedXor[i] ^ (byte)xorKey[i % xorKey.Length]);
            Assert.Equal(Convert.ToBase64String(expectedXor).TrimEnd('='), eid);
            Assert.DoesNotContain("=", eid);

            string trace = BilibiliAppFeedRules.GenerateTraceId(0x65667788L, "ABCDEF0123456789abcdef019999");
            string[] parts = trace.Split(':');
            Assert.Equal(4, parts.Length);
            Assert.Equal(32, parts[0].Length);
            Assert.Equal(16, parts[1].Length);
            Assert.Equal(parts[0].Substring(16, 16), parts[1]);
            Assert.EndsWith("65667788", parts[0], StringComparison.Ordinal);
            Assert.Equal("0", parts[2]);
            Assert.Equal("0", parts[3]);
        }

        [Theory]
        [InlineData(200L, -101, 1, 600f)]
        [InlineData(200L, -2, 1, 600f)]
        [InlineData(403L, -1, 1, 300f)]
        [InlineData(0L, -1, 1, 0f)]
        [InlineData(0L, -1, 2, 120f)]
        [InlineData(503L, -1, 2, 120f)]
        public void ComputeAppFeedBackoffSeconds_MatchesPolicy(long httpCode, int apiCode, int consecutiveFailures, float expectedSec)
        {
            Assert.Equal(expectedSec, BilibiliAppFeedRules.ComputeAppFeedBackoffSeconds(httpCode, apiCode, consecutiveFailures));
        }

        [Fact]
        public void BuildAppRecommendParams_AndHeaders_RespectPaginationAndAuth()
        {
            var p1 = BilibiliAppFeedRules.BuildAppRecommendParams(1, "tok_abc");
            Assert.Equal("0", p1["idx"]);
            Assert.Equal("true", p1["pull"]);
            Assert.Equal("tok_abc", p1["access_key"]);

            var p3 = BilibiliAppFeedRules.BuildAppRecommendParams(3, "");
            Assert.Equal("2", p3["idx"]);
            Assert.Equal("false", p3["pull"]);
            Assert.False(p3.ContainsKey("access_key"));

            var guestHeaders = BilibiliAppFeedRules.BuildAppRecommendHeaders("XY123", 0L, "deadbeef", "trace");
            Assert.Equal("android_hd", guestHeaders["app-key"]);
            Assert.Equal("prod", guestHeaders["env"]);
            Assert.False(guestHeaders.ContainsKey("x-bili-mid"));
            Assert.False(guestHeaders.ContainsKey("x-bili-aurora-eid"));
            foreach (var kv in guestHeaders)
                Assert.False(string.IsNullOrEmpty(kv.Value));

            var authHeaders = BilibiliAppFeedRules.BuildAppRecommendHeaders("XY123", 9527001L, "deadbeef", "trace");
            Assert.Equal("9527001", authHeaders["x-bili-mid"]);
            Assert.False(string.IsNullOrEmpty(authHeaders["x-bili-aurora-eid"]));
        }

        [Theory]
        [InlineData("av", "av", false, 1, true)]
        [InlineData("", "av", false, 1, true)]
        [InlineData("ad_av", "av", false, 1, false)]
        [InlineData("ad_web_s", "web", false, 1, false)]
        [InlineData("av", "av", true, 1, false)]
        [InlineData("av", "av", false, 0, false)]
        [InlineData("live", "live", false, 1, false)]
        [InlineData("bangumi", "bangumi", false, 1, false)]
        public void ShouldKeepAppRecommendCard_FiltersAdsAndNonPlayableItems(
            string cardGoto, string gotoKind, bool hasAdInfo, int canPlay, bool expected)
        {
            Assert.Equal(expected, BilibiliAppFeedRules.ShouldKeepAppRecommendCard(cardGoto, gotoKind, hasAdInfo, canPlay));
        }

        [Fact]
        public void ParseAppCardMetrics_ParsesFormattedViewsAndGuardsIconKinds()
        {
            var m1 = BilibiliAppFeedRules.ParseAppCardMetrics("37.1万", 1, "37.1万观看", "470", 3, "470弹幕");
            Assert.Equal(-1L, m1.Views);
            Assert.Equal("37.1万", m1.ViewsText);
            Assert.Equal(470L, m1.Danmaku);
            Assert.Equal("", m1.DanmakuText);

            var overlay = BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                Views = m1.Views,
                ViewsText = m1.ViewsText,
                Danmaku = m1.Danmaku,
                DanmakuText = m1.DanmakuText
            });
            Assert.Equal("37.1万播放 · 470弹幕", overlay);

            // Icon 4 (likes) on second slot must NOT be mislabeled as danmaku.
            var m2 = BilibiliAppFeedRules.ParseAppCardMetrics("8500", 1, "8500观看", "999", 4, "999点赞");
            Assert.Equal(8500L, m2.Views);
            Assert.Equal(-1L, m2.Danmaku);
            Assert.Equal("", m2.DanmakuText);
        }

        [Fact]
        public void BuildWebRecommendParams_IncludesV8FieldsAndRollingLastShowList()
        {
            var ring = new List<long>();
            BilibiliAppFeedRules.AppendRecentAids(ring, new[] { 101L, 102L, 103L, 102L }, maxCount: 3);
            Assert.Equal(new[] { 101L, 103L, 102L }, ring);

            BilibiliAppFeedRules.AppendRecentAids(ring, new[] { 104L }, maxCount: 3);
            Assert.Equal(new[] { 103L, 102L, 104L }, ring);

            var q = BilibiliAppFeedRules.BuildWebRecommendParams(2, 5, ring);
            Assert.Equal("V8", q["feed_version"]);
            Assert.Equal("1", q["homepage_ver"]);
            Assert.Equal("4", q["fresh_type"]);
            Assert.Equal("5", q["fresh_idx"]);
            Assert.Equal("5", q["fresh_idx_1h"]);
            Assert.Equal("5", q["brush"]);
            Assert.Equal("2", q["fetch_row"]);
            Assert.Equal("4", q["y_num"]);
            Assert.Equal(BilibiliAppFeedRules.WebRecommendLocation, q["web_location"]);
            Assert.Equal("av_103_av_102_av_104", q["last_showlist"]);
        }

        [Fact]
        public void TvQrKeyAndInternalTokenCookieGuards_WorkAsExpected()
        {
            string key = BilibiliAppFeedRules.FormatTvQrKey("abc123");
            Assert.Equal("tv:abc123", key);
            Assert.True(BilibiliAppFeedRules.IsTvQrKey(key, out string authCode));
            Assert.Equal("abc123", authCode);
            Assert.False(BilibiliAppFeedRules.IsTvQrKey("web_qr_key", out _));

            Assert.Equal("confirmed", BilibiliAppFeedRules.ClassifyTvQrPollCode(0));
            Assert.Equal("waiting", BilibiliAppFeedRules.ClassifyTvQrPollCode(86039));
            Assert.Equal("scanned", BilibiliAppFeedRules.ClassifyTvQrPollCode(86090));
            Assert.Equal("expired", BilibiliAppFeedRules.ClassifyTvQrPollCode(86038));

            Assert.True(BilibiliAppFeedRules.IsInternalTokenCookie(BilibiliAppFeedRules.InternalAccessKeyName, ".bilibili.com"));
            Assert.True(BilibiliAppFeedRules.IsInternalTokenCookie("anything", BilibiliAppFeedRules.InternalTokenDomain));
            Assert.False(BilibiliAppFeedRules.IsInternalTokenCookie("SESSDATA", ".bilibili.com"));
        }
    }
}
