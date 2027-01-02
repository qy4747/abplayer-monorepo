using System;
using Xunit;

namespace ABPlayer.Tests
{
    public sealed class BilibiliStatsTests
    {
        [Theory]
        [InlineData("0", true, 0L)]
        [InlineData(" 4374844 ", true, 4374844L)]
        [InlineData("-", false, -1L)]
        [InlineData("--", false, -1L)]
        [InlineData("", false, -1L)]
        [InlineData("-5", false, -1L)]
        [InlineData("12.3万", false, -1L)]
        public void TryParseCount_ValidatesNonNegativeIntegers(string raw, bool expectedOk, long expectedValue)
        {
            Assert.Equal(expectedOk, BilibiliStatsRules.TryParseCount(raw, out long actual));
            Assert.Equal(expectedValue, actual);
        }

        [Theory]
        [InlineData(-1L, "")]
        [InlineData(0L, "0")]
        [InlineData(358L, "358")]
        [InlineData(9999L, "9999")]
        [InlineData(10_000L, "1万")]
        [InlineData(18_798L, "1.8万")]
        [InlineData(120_000L, "12万")]
        [InlineData(2_808_595L, "280.8万")]
        [InlineData(9_999_999L, "999.9万")]
        [InlineData(10_000_000L, "1000万")]
        [InlineData(25_600_000L, "2560万")]
        [InlineData(99_999_999L, "9999万")]
        [InlineData(100_000_000L, "1亿")]
        [InlineData(125_000_000L, "1.2亿")]
        [InlineData(2_259_267_684L, "22.5亿")]
        public void FormatCount_MatchesBilibiliTruncatedChineseUnits(long count, string expected)
        {
            Assert.Equal(expected, BilibiliStatsRules.FormatCount(count));
        }

        [Theory]
        [InlineData("mp4a.a5.1")]
        [InlineData("mp4a.A6.2")]
        public void RankDashAudioCandidate_DolbyWithProfileRequiresDecoder(string codec)
        {
            Assert.Equal(10, BilibiliMediaUrlRules.RankDashAudioCandidate(codec, "audio/mp4", 6, true));
            Assert.Equal(-1, BilibiliMediaUrlRules.RankDashAudioCandidate(codec, "audio/mp4", 6, false));
        }

        [Fact]
        public void RankDashAudioCandidate_PrefersDolbyAndFlac_BlocksAc4_SupportsAacOnlyMode()
        {
            // FFmpeg audio + 5.1/7.1 SpatialDsp enabled: Dolby E-AC-3 > Hi-Res FLAC > AAC; AC-4 strictly excluded
            int dolbyEc3 = BilibiliMediaUrlRules.RankDashAudioCandidate("ec-3", "audio/mp4", 6, allowSurroundHiRes: true);
            int dolbyAc3 = BilibiliMediaUrlRules.RankDashAudioCandidate("ac-3", "audio/mp4", 6, allowSurroundHiRes: true);
            int flac = BilibiliMediaUrlRules.RankDashAudioCandidate("fLaC", "audio/mp4", 2, allowSurroundHiRes: true);
            int aac2 = BilibiliMediaUrlRules.RankDashAudioCandidate("mp4a.40.2", "audio/mp4", 2, allowSurroundHiRes: true);
            int aacUnk = BilibiliMediaUrlRules.RankDashAudioCandidate("mp4a.40.2", "audio/mp4", 0, allowSurroundHiRes: true);
            int ac4 = BilibiliMediaUrlRules.RankDashAudioCandidate("ac-4.02.01.00", "audio/mp4", 6, allowSurroundHiRes: true);

            Assert.True(dolbyEc3 > flac);
            Assert.Equal(dolbyEc3, dolbyAc3);
            Assert.True(flac > aac2);
            Assert.True(aac2 > aacUnk);
            Assert.Equal(-1, ac4);
            Assert.True(BilibiliMediaUrlRules.IsSurroundOrHiResAudio("ec-3", "audio/mp4"));
            Assert.True(BilibiliMediaUrlRules.IsSurroundOrHiResAudio("fLaC", "audio/mp4"));
            Assert.False(BilibiliMediaUrlRules.IsSurroundOrHiResAudio("mp4a.40.2", "audio/mp4"));

            // Standard AAC-only fallback mode: Dolby & FLAC rejected (-1), 2.0 AAC preferred over unknown/mono/5.1 AAC
            Assert.Equal(-1, BilibiliMediaUrlRules.RankDashAudioCandidate("ec-3", "audio/mp4", 6, allowSurroundHiRes: false));
            Assert.Equal(-1, BilibiliMediaUrlRules.RankDashAudioCandidate("fLaC", "audio/mp4", 2, allowSurroundHiRes: false));
            Assert.Equal(-1, BilibiliMediaUrlRules.RankDashAudioCandidate("ac-4", "audio/mp4", 6, allowSurroundHiRes: false));
            int fbAac2 = BilibiliMediaUrlRules.RankDashAudioCandidate("mp4a.40.2", "audio/mp4", 2, allowSurroundHiRes: false);
            int fbAacUnk = BilibiliMediaUrlRules.RankDashAudioCandidate("mp4a.40.2", "audio/mp4", 0, allowSurroundHiRes: false);
            int fbAac1 = BilibiliMediaUrlRules.RankDashAudioCandidate("mp4a.40.2", "audio/mp4", 1, allowSurroundHiRes: false);
            int fbAac6 = BilibiliMediaUrlRules.RankDashAudioCandidate("mp4a.40.2", "audio/mp4", 6, allowSurroundHiRes: false);
            Assert.True(fbAac2 > fbAacUnk);
            Assert.True(fbAacUnk > fbAac1);
            Assert.True(fbAac1 > fbAac6);
            Assert.True(fbAac6 > 0);
        }

        [Fact]
        public void FormatCardOverlay_Ugc_ShowsViewsAndDanmaku()
        {
            Assert.Equal("437.4万播放 · 6.6万弹幕", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                Views = 4_374_844,
                Danmaku = 66_676,
                Replies = 7_302
            }));

            Assert.Equal("0播放 · 0弹幕", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                Views = 0,
                Danmaku = 0
            }));

            Assert.Equal("1.9万播放", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                Views = 19_874
            }));

            // Dynamic feed pre-formatted text fallback
            Assert.Equal("12.3万播放 · 345弹幕", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                ViewsText = "12.3万",
                DanmakuText = "345"
            }));

            // History or missing stats hides the overlay cleanly
            Assert.Equal("", BilibiliStatsRules.FormatCardOverlay(null));
            Assert.Equal("", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats()));
        }

        [Fact]
        public void FormatCardOverlay_Pgc_ShowsOrderAndScore()
        {
            Assert.Equal("22.6亿播放 · 8.8分", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                IsPgc = true,
                ViewsText = "22.6亿次播放",
                ScoreText = "8.8"
            }));

            Assert.Equal("123.4万追番 · 9.6分", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                IsPgc = true,
                ViewsText = "123.4万追番",
                ScoreText = "9.6分"
            }));

            Assert.Equal("22.5亿播放", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                IsPgc = true,
                Views = 2_259_267_684,
                ScoreText = "0.0"
            }));
        }

        [Fact]
        public void FormatCardOverlay_Live_PrefersWatchedOverPopularity()
        {
            Assert.Equal("1.8万看过", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                IsLive = true,
                IsLiveWatched = true,
                Views = 18_798,
                ViewsText = "1.8万"
            }));

            Assert.Equal("83.4万人气", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                IsLive = true,
                IsLiveWatched = false,
                Views = 834_358
            }));

            Assert.Equal("", BilibiliStatsRules.FormatCardOverlay(new BilibiliMediaStats
            {
                IsLive = true,
                IsLiveWatched = false,
                Views = 0
            }));
        }

        [Fact]
        public void FormatCommentsButtonLabel_FormatsPositiveReplyCounts()
        {
            Assert.Equal("评论", BilibiliStatsRules.FormatCommentsButtonLabel(null));
            Assert.Equal("评论", BilibiliStatsRules.FormatCommentsButtonLabel(new BilibiliMediaStats { Replies = -1 }));
            Assert.Equal("评论", BilibiliStatsRules.FormatCommentsButtonLabel(new BilibiliMediaStats { Replies = 0 }));
            Assert.Equal("评论 7302", BilibiliStatsRules.FormatCommentsButtonLabel(new BilibiliMediaStats { Replies = 7302 }));
            Assert.Equal("评论 1.2万", BilibiliStatsRules.FormatCommentsButtonLabel(new BilibiliMediaStats { Replies = 12_500 }));
        }

        [Fact]
        public void FormatIntroSummaryLines_IncludesFullStatsAndPublishTime()
        {
            // 2026-06-15 10:30:00 UTC => 2026-06-15 18:30 (+08:00)
            long pubUtc = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            var lines = BilibiliStatsRules.FormatIntroSummaryLines(new BilibiliMediaStats
            {
                Views = 4_374_844,
                Danmaku = 66_676,
                Replies = 7_302,
                Likes = 134_474,
                Coins = 192_342,
                Favorites = 27_202,
                Shares = 2_487,
                PubDateUtc = pubUtc
            }, TimeSpan.FromHours(8));

            Assert.Equal(3, lines.Count);
            Assert.Equal("437.4万播放  ·  6.6万弹幕  ·  7302评论", lines[0]);
            Assert.Equal("13.4万赞  ·  19.2万投币  ·  2.7万收藏  ·  2487分享", lines[1]);
            Assert.Equal("发布于 2026-06-15 18:30", lines[2]);
        }

        [Fact]
        public void MergeFrom_EnrichesMissingFieldsWithoutClobberingExistingValues()
        {
            var stats = new BilibiliMediaStats
            {
                Views = 120_000,
                Danmaku = 450,
                Likes = 3_200
            };
            var clone = stats.Clone();

            Assert.True(stats.MergeFrom(new BilibiliMediaStats
            {
                Replies = 890,
                Coins = 500,
                Favorites = 1_200
            }));
            Assert.Equal(1, stats.Revision);
            Assert.Equal(120_000, stats.Views);
            Assert.Equal(450, stats.Danmaku);
            Assert.Equal(890, stats.Replies);
            Assert.Equal(500, stats.Coins);
            Assert.Equal(1_200, stats.Favorites);

            // Merging identical values must not bump Revision
            Assert.False(stats.MergeFrom(new BilibiliMediaStats { Replies = 890 }));
            Assert.Equal(1, stats.Revision);

            // Clone stays isolated
            Assert.Equal(-1, clone.Replies);
        }
    }
}
