using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using ABPlayer;
using Xunit;

public class LoungeTests
{
    [Fact]
    public void BiliLyricsOnlyQueryRecognizedMusicAndMatchExactRecordingMetadata()
    {
        Assert.Equal("星光", LoungeRules.RecognizedSongTitle("发现《星光》"));
        Assert.Empty(LoungeRules.RecognizedSongTitle("私人收藏《星光》"));
        Assert.Empty(LoungeRules.RecognizedSongTitle("发现《星光》《月光》"));
        Assert.Empty(LoungeRules.RecognizedSongTitle(null));
        const string lrc = "[00:01.20]甲\n[00:10]乙\n[00:30]丙";
        const string video = "在录音室听 歌手甲《星光》【Hi-res】";
        var rejected = new[]
        {
            ("星光", "其他歌手", 180d, lrc), ("星光 (现场)", "歌手甲", 180d, lrc),
            ("星光", "歌手甲", 183d, lrc), ("星光", "歌手甲", double.NaN, lrc),
            ("星光", "歌手甲", 180d, "无时间戳"), ("星光", "歌手甲", 180d, lrc + "\n[04:00]丁")
        };
        Assert.Null(LoungeRules.MatchSyncedLyrics("星光", video, 180, rejected));
        var found = LoungeRules.MatchSyncedLyrics("星光", video, 180, rejected
            .Append(("星光", "歌手甲", 182d, lrc.Replace("甲", "旧")))
            .Append(("星光", "歌手甲", 179.4d, lrc)));
        Assert.Equal((1200L, "甲", ""), found.Lines[0]);
        Assert.Equal(1, found.IndexAt(12500));
    }

    [Theory]
    [InlineData("CoMiC", true, false)]
    [InlineData(" MUSIC ", false, true)]
    [InlineData("search", false, false)]
    public void SeparateModes(string capability, bool comic, bool music)
    {
        string[] caps = { null, capability, "search" };
        Assert.False(ExternalSourceRules.IsVideoMode("read_listen", caps));
        Assert.Equal(comic, ExternalSourceRules.IsComicMode("read_listen", caps));
        Assert.Equal(music, ExternalSourceRules.IsMusicMode("read_listen", caps));
        Assert.Equal(comic || music, ExternalSourceRules.IsLoungeMode("read_listen", caps));
        Assert.True(ExternalSourceRules.IsVideoMode("video", new[] { "catalog" }));
        Assert.False(ExternalSourceRules.IsLoungeMode("video", null));
    }

    [Fact]
    public void RouteByKindBeforeCount()
    {
        Assert.True(LoungeRules.IsTrack("track", 30));
        Assert.True(LoungeRules.IsTrack(null, 1));
        Assert.False(LoungeRules.IsTrack("", 2));
        Assert.False(LoungeRules.IsTrack("album", 1));
        Assert.False(LoungeRules.IsTrack("playlist", 0));
    }

    [Fact]
    public void PagesEscapeOpaqueIdsOnceAndPreferEpisode()
    {
        const string expected = "/api/v1/modes/a%2Fb/pages?id=book%3A%3A1&chapterId=%2B%26%20%2F&chapterIndex=4&routeId=a%26b&extra=%7B%22n%22%3A1%7D";
        foreach (string extra in new[] { "", "{\"n\":1}" })
            Assert.Equal(expected, LoungeRules.PagesPath("a/b", "book::1", "+& /", 4, "a&b", extra,
                extra == "" ? "{\"n\":1}" : "{\"n\":2}"));
    }

    [Fact]
    public void WindowAndMedian()
    {
        Assert.Equal(new[] { 4, 5, 6, 7, 8, 9 }, Enumerable.Range(0, 100).Where(i => LoungeRules.InWindow(i, 6)));
        Assert.Equal(new[] { 4, 5, 6, 7, 8, 9 }, Enumerable.Range(0, 100).Where(i => LoungeRules.InComicWindow(i, 6, webtoon: false)));
        Assert.Equal(new[] { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14 }, Enumerable.Range(0, 100).Where(i => LoungeRules.InComicWindow(i, 6, webtoon: true)));
        Assert.True(LoungeRules.Webtoon("auto", new[] { 0f, 2.2f, 5f, 1f }));
        Assert.False(LoungeRules.Webtoon("auto", new[] { 1.5f, 1.6f, 6f }));
        Assert.False(LoungeRules.Webtoon("page", new[] { 3f }));
        Assert.True(LoungeRules.Webtoon("webtoon", Array.Empty<float>()));
    }

    [Fact]
    public void ChapterSwitchPreservesReadingModeAndRestoresSavedPreference()
    {
        // Manual webtoon (mode=2) stays webtoon across chapters of the same work even when chapter hint is auto/empty.
        LoungeRules.ResolveChapterReadingMode(sameWork: true, currentMode: 2, currentWebtoon: true, savedMode: 0, chapterModeHint: "auto",
            out int mode, out bool webtoon, out bool decided);
        Assert.Equal(2, mode);
        Assert.True(webtoon);
        Assert.True(decided);

        // Manual spread (mode=1) and single (mode=3) stay preserved across chapters.
        LoungeRules.ResolveChapterReadingMode(true, 1, false, 0, "webtoon", out mode, out webtoon, out decided);
        Assert.Equal(1, mode);
        Assert.False(webtoon);
        Assert.True(decided);
        LoungeRules.ResolveChapterReadingMode(true, 3, false, 0, "webtoon", out mode, out webtoon, out decided);
        Assert.Equal(3, mode);
        Assert.False(webtoon);
        Assert.True(decided);

        // Auto-webtoon stays sticky within the same work so square chapter cover slices don't revert to auto-spread.
        LoungeRules.ResolveChapterReadingMode(true, 0, true, 0, "auto", out mode, out webtoon, out decided);
        Assert.Equal(0, mode);
        Assert.True(webtoon);
        Assert.True(decided);

        // Reopening a work from catalog restores its saved manual webtoon mode.
        LoungeRules.ResolveChapterReadingMode(false, 0, false, 2, "auto", out mode, out webtoon, out decided);
        Assert.Equal(2, mode);
        Assert.True(webtoon);
        Assert.True(decided);

        // Opening a fresh work with no saved mode falls back to auto detection.
        LoungeRules.ResolveChapterReadingMode(false, 2, true, 0, "auto", out mode, out webtoon, out decided);
        Assert.Equal(0, mode);
        Assert.False(webtoon);
        Assert.False(decided);
    }

    [Fact]
    public void WebtoonScrollClampsShortTailWithoutHeightCollapseAndReportsEndOverscroll()
    {
        // Two slices: 800px + 450px = 1250px total, viewport = 1044px.
        float[] heights = { 800f, 450f };
        int page = 0;
        float ratio = 0f;

        // Scroll past the bottom: must stop at page 0 with top = 206px so bottom of slice 1 stays flush with viewport (1044px filled).
        float over = LoungeRules.StepWebtoonScroll(heights.Length, ref page, ref ratio, 500f, 1044f, i => heights[i], out bool hitStart, out bool hitEnd);
        Assert.False(hitStart);
        Assert.True(hitEnd);
        Assert.Equal(0, page);
        Assert.Equal(206f / 800f, ratio, 4);
        Assert.Equal(1044f, LoungeRules.ComputeWebtoonRemainingHeight(heights.Length, page, ratio, i => heights[i]), 2);
        Assert.True(over > 200f);

        // Further deliberate upward drag at chapter end keeps position clamped and reports full drag as overscroll.
        float over2 = LoungeRules.StepWebtoonScroll(heights.Length, ref page, ref ratio, 90f, 1044f, i => heights[i], out _, out bool hitEnd2);
        Assert.True(hitEnd2);
        Assert.Equal(0, page);
        Assert.Equal(206f / 800f, ratio, 4);
        Assert.Equal(90f, over2, 2);

        // Scrolling upward past start clamps cleanly at (0, 0).
        float overTop = LoungeRules.StepWebtoonScroll(heights.Length, ref page, ref ratio, -600f, 1044f, i => heights[i], out bool hitStart2, out bool hitEnd3);
        Assert.True(hitStart2);
        Assert.False(hitEnd3);
        Assert.Equal(0, page);
        Assert.Equal(0f, ratio, 4);
        Assert.Equal(0f, overTop, 4);
    }

    [Fact]
    public void ZipOnlyInflatesRequestedPage()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            int ordinal = 0;
            foreach (string path in new[] { "c/10.png", "c/2.WEBP", "__MACOSX/img.png", "c/1.jpg", "../x.png", "Thumbs.db", "c/.p.jpg" })
            {
                using var data = zip.CreateEntry(path).Open();
                data.WriteByte((byte)ordinal++);
            }
        }
        var bytes = buffer.ToArray();
        Assert.Equal(new[] { "c/1.jpg", "c/2.WEBP", "c/10.png" }, LoungeRules.ListPages(new MemoryStream(bytes)));
        Assert.Equal(new byte[] { 1 }, LoungeRules.ReadPage(new MemoryStream(bytes), "c/2.WEBP"));
        Assert.Throws<InvalidDataException>(() => LoungeRules.ReadBytes(buffer, long.MaxValue, 1024));
        Assert.True(LoungeRules.Natural("卷2 第3章", "卷2 第12章") < 0);
        Assert.True(LoungeRules.Natural("卷020", "卷10000000000000000000000000") < 0);
    }

    [Fact]
    public void LyricsHandleFractionsRepeatedStampsTranslationAndSeek()
    {
        var l = LoungeLyrics.Parse("[ar:A]\n[00:02.001][00:04.20]b\n[00:01.42]a", "[00:01.420]甲");
        Assert.Equal(3, l.Lines.Count);
        Assert.Equal(-1, l.IndexAt(1419));
        Assert.Equal("甲", l.Lines[l.IndexAt(1420)].translation);
        Assert.Equal(1, l.IndexAt(4200 - 1));
        Assert.Equal(2, l.IndexAt(4200));
        Assert.Equal(0, l.IndexAt(2000));
        Assert.Empty(LoungeLyrics.Parse("").Lines);
        Assert.Equal(850, LoungeLyrics.Parse("[offset:+150]\n[00:01]a").Lines[0].ms);
    }

    [Fact]
    public void ComicBorderlessSlideRules()
    {
        // LTR: next page enters from right (+1); RTL (manga): next page enters from left (-1).
        Assert.Equal(1, LoungeRules.ResolveComicSlideSign(1, rtl: false));
        Assert.Equal(-1, LoungeRules.ResolveComicSlideSign(-1, rtl: false));
        Assert.Equal(-1, LoungeRules.ResolveComicSlideSign(1, rtl: true));
        Assert.Equal(1, LoungeRules.ResolveComicSlideSign(-1, rtl: true));
        Assert.Equal(0, LoungeRules.ResolveComicSlideSign(0, rtl: false));

        // Cubic ease bounds & monotonic ease-out.
        Assert.Equal(0f, LoungeRules.CubicEaseOut(-0.2f));
        Assert.Equal(1f, LoungeRules.CubicEaseOut(1.5f));
        Assert.True(LoungeRules.CubicEaseOut(0.5f) > 0.8f);

        // Raw RGBA packet header validation (background Android decode -> zero-copy SetPixelData).
        var validPacket = new sbyte[8 + 4 * 3 * 4];
        validPacket[0] = 4; // width = 4
        validPacket[4] = 3; // height = 3
        Assert.True(LoungeRules.TryParseRawRgbaHeader(validPacket, LoungeRules.ComicMaxEdge, out int rw, out int rh));
        Assert.Equal(4, rw);
        Assert.Equal(3, rh);
        Assert.False(LoungeRules.TryParseRawRgbaHeader(new sbyte[16], LoungeRules.ComicMaxEdge, out _, out _));
        Assert.False(LoungeRules.TryParseRawRgbaHeader(null, LoungeRules.ComicMaxEdge, out _, out _));
    }

    [Fact]
    public void TallComicPacketsStillRespectTheSquarePixelBudget()
    {
        static sbyte[] Packet(int w, int h)
        {
            var bytes = new sbyte[8 + w * h * 4];
            Buffer.BlockCopy(BitConverter.GetBytes(w), 0, bytes, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(h), 0, bytes, 4, 4);
            return bytes;
        }
        var strip = Packet(400, 4000);
        Assert.True(LoungeRules.TryParseRawRgbaHeader(strip, LoungeRules.ComicMaxEdge, out var w, out var h, LoungeRules.MaxEdge));
        Assert.Equal((400, 4000), (w, h));
        Assert.False(LoungeRules.TryParseRawRgbaHeader(strip, LoungeRules.ComicMaxEdge, out _, out _));
        Assert.False(LoungeRules.TryParseRawRgbaHeader(Packet(1, 4097), 2048, out _, out _, 4096));
        Assert.False(LoungeRules.TryParseRawRgbaHeader(Packet(2049, 1), 2048, out _, out _, 4096));
        Assert.True(LoungeRules.TryParseRawRgbaHeader(Packet(8, 32), 16, out _, out _, 32));
        Assert.False(LoungeRules.TryParseRawRgbaHeader(Packet(9, 32), 16, out _, out _, 32));
        Assert.False(LoungeRules.TryParseRawRgbaHeader(Packet(1, 513), 512, out _, out _));
    }

    [Fact]
    public void ComicChromeLayoutFollowsScaleAndClampsSafely()
    {
        LoungeRules.ComputeComicChromeLayout(1.0f, out float w1, out float h1, out float sx1, out float sy1, out float py1);
        Assert.Equal(1.92f, w1, 3);
        Assert.Equal(1.08f, h1, 3);
        Assert.Equal(0.91f, sx1, 3);
        Assert.Equal(-0.571f, sy1, 3);
        Assert.Equal(-0.60f, py1, 3);

        // Shrinking below 1.0x keeps chrome at standard 1.0x bounds so handles never crowd dock buttons.
        LoungeRules.ComputeComicChromeLayout(0.65f, out float wSmall, out float hSmall, out float sxSmall, out float sySmall, out float pySmall);
        Assert.Equal(w1, wSmall, 3);
        Assert.Equal(h1, hSmall, 3);
        Assert.Equal(sx1, sxSmall, 3);
        Assert.Equal(sy1, sySmall, 3);
        Assert.Equal(py1, pySmall, 3);

        // Moderate zoom expands TopBar and bottom handles smoothly outward past comic edges.
        LoungeRules.ComputeComicChromeLayout(1.36f, out float wMid, out float hMid, out float sxMid, out float syMid, out float pyMid);
        Assert.True(wMid > w1 && hMid > h1);
        Assert.True(sxMid > sx1 && syMid < sy1 && pyMid < py1);
        Assert.Equal(-0.5f * hMid - 0.06f, pyMid, 3);

        // Deep zoom caps chrome expansion so controls stay reachable while depth/Z keeps them clickable on top.
        LoungeRules.ComputeComicChromeLayout(2.20f, out float wMax, out float hMax, out _, out _, out _);
        Assert.Equal(LoungeRules.ComicBaseWidth * LoungeRules.ComicChromeMaxScale, wMax, 3);
        Assert.Equal(LoungeRules.ComicBaseHeight * LoungeRules.ComicChromeMaxScale, hMax, 3);

        // Invalid scale falls back safely to 1.0x.
        LoungeRules.ComputeComicChromeLayout(float.NaN, out float wNan, out float hNan, out _, out _, out _);
        Assert.Equal(w1, wNan, 3);
        Assert.Equal(h1, hNan, 3);
    }

    [Fact]
    public void IdjPluginChannelAuthPathsAndBadgeRules()
    {
        Assert.True(LoungeRules.TryExtractIdjPluginId("p:com.iduanju.music.netease", out string pid));
        Assert.Equal("com.iduanju.music.netease", pid);
        Assert.False(LoungeRules.TryExtractIdjPluginId("c:cms1", out _));
        Assert.False(LoungeRules.TryExtractIdjPluginId("p:", out _));
        Assert.False(LoungeRules.TryExtractIdjPluginId("p:bad id", out _));

        Assert.Equal("/api/v1/idj/plugins/com.iduanju.music.netease/auth", LoungeRules.PluginAuthPath(pid));
        Assert.Equal("/api/v1/idj/plugins/com.iduanju.music.netease/auth?refresh=1", LoungeRules.PluginAuthPath(pid, true));
        Assert.Equal("/api/v1/idj/plugins/com.iduanju.music.netease/auth/qr/start", LoungeRules.PluginQrStartPath(pid));
        Assert.Equal("/api/v1/idj/plugins/com.iduanju.music.netease/auth/qr/poll?sessionId=a%2Bb", LoungeRules.PluginQrPollPath(pid, "a+b"));
        Assert.Equal("/api/v1/idj/plugins/com.iduanju.music.netease/auth/logout", LoungeRules.PluginLogoutPath(pid));

        Assert.Equal("✓ 小明·VIP", LoungeRules.FormatPluginAccountBadge("小明", "黑胶 VIP"));
        Assert.Equal("✓ 一二三四五六…·VIP", LoungeRules.FormatPluginAccountBadge("一二三四五六七八", "黑胶 VIP"));
        Assert.Equal("✓ 普通用户", LoungeRules.FormatPluginAccountBadge("普通用户", "已登录"));
        Assert.Equal("✓ VIP", LoungeRules.FormatPluginAccountBadge("", "汽水 VIP"));
        Assert.Equal("✓ 已登录", LoungeRules.FormatPluginAccountBadge("", ""));
    }

    [Fact]
    public void StageSpectrumSmoothingPaletteAndLyricLayoutRules()
    {
        // Theme & lyric mode cycling (8 themes: 3 sculpture/rain + 5 worlds)
        Assert.Equal(MusicStageTheme.Ink, LoungeStageRules.NextTheme(MusicStageTheme.Ferrofluid));
        Assert.Equal(MusicStageTheme.Rain, LoungeStageRules.NextTheme(MusicStageTheme.Ink));
        Assert.Equal(MusicStageTheme.EventHorizon, LoungeStageRules.NextTheme(MusicStageTheme.Rain));
        Assert.Equal(MusicStageTheme.Bloom, LoungeStageRules.NextTheme(MusicStageTheme.WhaleSong));
        Assert.Equal("万物有声", LoungeStageRules.ThemeDisplayName(MusicStageTheme.Bloom));
        Assert.Equal(MusicStageTheme.Ferrofluid, LoungeStageRules.NextTheme(MusicStageTheme.Bloom));
        Assert.Equal(MusicStageTheme.EventHorizon, LoungeStageRules.NormalizeTheme(0));
        Assert.Equal(MusicStageTheme.EventHorizon, LoungeStageRules.NormalizeTheme(1));
        Assert.Equal(MusicStageTheme.Ferrofluid, LoungeStageRules.NormalizeTheme((int)MusicStageTheme.Ferrofluid));
        Assert.Equal(MusicStageLyricMode.Cinema, LoungeStageRules.NextLyricMode(MusicStageLyricMode.Stage));
        Assert.Equal(MusicStageLyricMode.Projection, LoungeStageRules.NextLyricMode(MusicStageLyricMode.Minimal));
        Assert.Equal(MusicStageLyricMode.Stage, LoungeStageRules.NextLyricMode(MusicStageLyricMode.Projection));
        Assert.Equal("磁流体", LoungeStageRules.ThemeDisplayName(MusicStageTheme.Ferrofluid));
        Assert.Equal("流光", LoungeStageRules.LyricModeDisplayName(MusicStageLyricMode.Stage));

        // Preview spectrum synthesis stays in [0, 1] and smoothing attacks faster than release
        var raw = new float[LoungeStageRules.SpectrumPacketLength];
        var smooth = new float[LoungeStageRules.SpectrumPacketLength];
        LoungeStageRules.SynthesizePreviewSpectrum(1.25f, raw);
        Assert.All(raw, v => Assert.InRange(v, 0f, 1f));
        Assert.True(raw[LoungeStageRules.BassIndex] > 0f);

        raw[0] = 1f;
        LoungeStageRules.SmoothSpectrumFrame(raw, smooth, 1f / 72f);
        float afterAttack = smooth[0];
        Assert.True(afterAttack > 0.25f && afterAttack < 1f);
        raw[0] = 0f;
        LoungeStageRules.SmoothSpectrumFrame(raw, smooth, 1f / 72f);
        float drop = afterAttack - smooth[0];
        Assert.True(drop > 0f && drop < afterAttack * 0.35f);

        // Cover palette extraction picks vivid album color vs deterministic fallback for monochrome/null
        var vividCover = new byte[16 * 16 * 4];
        for (int i = 0; i < 16 * 16; i++)
        {
            vividCover[i * 4 + 0] = 240; // vivid red/coral cover
            vividCover[i * 4 + 1] = 52;
            vividCover[i * 4 + 2] = 96;
            vividCover[i * 4 + 3] = 255;
        }
        LoungeStageRules.ExtractHarmoniousPalette(vividCover, 16, 16, "songA", out var pA, out var sA, out var cA);
        Assert.True(pA.R > pA.G && pA.R > pA.B);
        Assert.InRange(sA.R, 0f, 1f);
        Assert.InRange(cA.B, 0f, 1f);

        LoungeStageRules.ExtractHarmoniousPalette(null, 0, 0, "seedSong", out var fb1, out _, out _);
        LoungeStageRules.ExtractHarmoniousPalette(null, 0, 0, "seedSong", out var fb2, out _, out _);
        Assert.Equal(fb1.R, fb2.R, 4);
        Assert.Equal(fb1.G, fb2.G, 4);

        // Lyric progress & 3D depth slot layout
        var parsed = LoungeLyrics.Parse("[00:01.00]第一句\n[00:05.00]第二句");
        Assert.Equal(0.5f, LoungeStageRules.ComputeLyricLineProgress(parsed.Lines, 0, 3000, 10000), 2);
        LoungeStageRules.ComputeLyricSlotLayout(0, MusicStageLyricMode.Stage, 0.8f, out float y0, out float z0, out float sc0, out float a0);
        LoungeStageRules.ComputeLyricSlotLayout(1, MusicStageLyricMode.Stage, 0.8f, out float y1, out float z1, out float sc1, out float a1);
        Assert.Equal(0f, y0, 3);
        Assert.True(z0 < z1); // active line pops forward in 3D depth
        Assert.True(sc0 > sc1 && a0 > a1);
        Assert.True(y1 < y0); // upcoming line sits below active line

        LoungeStageRules.ComputeLyricSlotLayout(2, MusicStageLyricMode.Minimal, 0f, out _, out _, out _, out float minFarAlpha);
        Assert.Equal(0f, minFarAlpha, 3);
    }

    [Theory]
    [InlineData(3f, 3.2f, 0f)]
    [InlineData(1.2f, 1.28f, 0f)]
    [InlineData(4.05f, 4.32f, 3f)]
    [InlineData(18.8f, 21.6f, 0f)]
    public void VenueLyricsKeepProjectedTextAndFlightInFrontOfScreen(float distance, float width, float radius)
    {
        var fit = LoungeStageRules.FitVenueLyrics(distance, width, radius);
        float wall = distance - (radius > 0 ? radius * (1f - MathF.Cos(width * .5f / radius)) : 0f);
        // Bound the projected quads, shader drift and outgoing particles in compact mode.
        Assert.True(fit.depth + (5.25f - 3.5f) * fit.travel < wall);
        Assert.True(fit.depth - (3.5f - 2.5f) * fit.travel > 1.52f * fit.uiScale);
        Assert.InRange(fit.size / fit.depth, .18f, .29f);
        Assert.True(3.2f * fit.uiScale < wall);
    }

    [Fact]
    public void ComicSwipeThresholdScalesDownWhenPanelIsEnlarged()
    {
        Assert.Equal(72f, LoungeRules.ResolveComicSwipeThresholdPx(0.58f), 3);
        Assert.Equal(72f, LoungeRules.ResolveComicSwipeThresholdPx(0.35f), 3);
        Assert.Equal(72f, LoungeRules.ResolveComicSwipeThresholdPx(float.NaN), 3);

        float at2x = LoungeRules.ResolveComicSwipeThresholdPx(0.58f * 2f);
        Assert.Equal(36f, at2x, 3);

        Assert.Equal(LoungeRules.ComicSwipeMinPx, LoungeRules.ResolveComicSwipeThresholdPx(4.5f), 3);
        Assert.Equal(LoungeRules.ComicTapDragMinPx,
            LoungeRules.ResolveComicSwipeThresholdPx(4.5f, LoungeRules.ComicTapDragBasePx, LoungeRules.ComicTapDragMinPx), 3);
    }

    [Fact]
    public void GatheringNeedsSustainedRiseAndPausesWithAudio()
    {
        var d = new StageDynamics();
        for (int i=0; i<240; i++) d.Step(.17f,.19f,.1f,1f/72);
        d.Step(1,1,1,1f/72);
        Assert.Equal(0, d.Gather);
        for (int i=0; i<72; i++) d.Step(.68f,.79f,.4f,1f/72);
        Assert.True(d.Gather > .95f);
        float paused = d.Gather;
        d.Step(0,0,0,0);
        Assert.Equal(paused, d.Gather);
        for (int i=0; i<240; i++) d.Step(.68f,.79f,.4f,1f/72);
        Assert.Equal(0, d.Gather);
    }

    [Fact]
    public async Task MusicLoginImageNeedsPairingAndCanBeDisplayedOnce()
    {
        Assert.False(LoungeLoginRelay.PrivateV4(IPAddress.Any));
        Assert.True(LoungeLoginRelay.PrivateV4(new IPAddress(new byte[] { 192, 168, 0, 1 })));
        Assert.Throws<ArgumentException>(() => new LoungeLoginRelay(IPAddress.Any, new byte[]{1}, 5));
        var payload = Encoding.ASCII.GetBytes("test-image");
        using var relay = new LoungeLoginRelay(IPAddress.Loopback, payload, 15);
        using var client = new HttpClient(new HttpClientHandler { UseProxy=false }) { Timeout=TimeSpan.FromSeconds(4) };
        var home = await client.GetStringAsync(relay.Address);
        Assert.DoesNotContain(Convert.ToBase64String(payload), home);
        Assert.DoesNotContain(relay.Pin, home);
        Task<HttpResponseMessage> Pair(string code) => client.PostAsync(relay.Address + "/show",
            new FormUrlEncodedContent(new[] { new System.Collections.Generic.KeyValuePair<string,string>("pin", code) }));
        using var wrong = await Pair(relay.Pin == "000000" ? "123456" : "000000");
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.False(relay.Delivered);
        using var ok = await Pair(relay.Pin);
        Assert.True(ok.Headers.CacheControl.NoStore);
        Assert.Contains("data:image/png;base64," + Convert.ToBase64String(payload), await ok.Content.ReadAsStringAsync());
        for (int i=0; i<100 && !relay.Closed; i++) await Task.Delay(10);
        Assert.True(relay.Delivered && relay.Closed);
    }

    [Fact]
    public void ComicStereoRoutingAndFallbackRules()
    {
        // PcFirst prefers PC when online, seamlessly falls back to OnDevice when offline or failed.
        var d1 = ComicStereoRules.ResolveRoute(ComicStereoSourcePreference.PcFirst, pcAvailable: true, pcFailedForPage: false, deviceAvailable: true, deviceFailedForPage: false);
        Assert.Equal(ComicStereoRoute.PcSbs, d1.Route);
        Assert.False(d1.IsAutoFallback);

        var d2 = ComicStereoRules.ResolveRoute(ComicStereoSourcePreference.PcFirst, pcAvailable: false, pcFailedForPage: false, deviceAvailable: true, deviceFailedForPage: false);
        Assert.Equal(ComicStereoRoute.OnDevice, d2.Route);
        Assert.True(d2.IsAutoFallback);

        var d3 = ComicStereoRules.ResolveRoute(ComicStereoSourcePreference.PcFirst, pcAvailable: true, pcFailedForPage: true, deviceAvailable: true, deviceFailedForPage: false);
        Assert.Equal(ComicStereoRoute.OnDevice, d3.Route);
        Assert.True(d3.IsAutoFallback);

        // DeviceOnly stays on device even when PC is online.
        var d4 = ComicStereoRules.ResolveRoute(ComicStereoSourcePreference.DeviceOnly, pcAvailable: true, pcFailedForPage: false, deviceAvailable: true, deviceFailedForPage: false);
        Assert.Equal(ComicStereoRoute.OnDevice, d4.Route);
        Assert.False(d4.IsAutoFallback);

        // Both unavailable returns None so reader cleanly restores 2D.
        var d5 = ComicStereoRules.ResolveRoute(ComicStereoSourcePreference.PcFirst, pcAvailable: true, pcFailedForPage: true, deviceAvailable: true, deviceFailedForPage: true);
        Assert.Equal(ComicStereoRoute.None, d5.Route);
    }

    [Fact]
    public void ComicStereoAvmPathRewriteAndUploadRouting()
    {
        Assert.True(ComicStereoRules.TryBuildAvmSpatialPhotoPath(
            "http://192.0.2.5:8770/api/quest/photos/42?library=lib-abc", "", 2048, out string avmPath));
        Assert.Equal("/api/spatial/photos/42?library=lib-abc&max_edge=2048", avmPath);

        // Archives, external URLs, and local files must route through POST /api/spatial/photos/render.
        Assert.False(ComicStereoRules.TryBuildAvmSpatialPhotoPath(
            "http://192.0.2.5:8770/api/quest/photos/42?library=lib-abc", "01.jpg", 2048, out _));
        Assert.False(ComicStereoRules.TryBuildAvmSpatialPhotoPath(
            "https://cdn.example.test/manga/01.jpg", "", 2048, out _));
        Assert.False(ComicStereoRules.TryBuildAvmSpatialPhotoPath(
            "/sdcard/Download/ABPlayer/Lounge/01.jpg", "", 2048, out _));
        Assert.Equal("/api/spatial/photos/render?max_edge=2048", ComicStereoRules.BuildUploadSpatialPhotoPath(2048));
        Assert.Equal("/api/spatial/photos/render?max_edge=4096", ComicStereoRules.BuildUploadSpatialPhotoPath(9999));

        // Full-SBS aspect validation rejects odd width or mismatched aspect.
        Assert.True(ComicStereoRules.IsValidFullSbsDimensions(2400, 1700, 1200, 1700));
        Assert.False(ComicStereoRules.IsValidFullSbsDimensions(2401, 1700, 1200, 1700));
        Assert.False(ComicStereoRules.IsValidFullSbsDimensions(1200, 1700, 1200, 1700));
    }

    [Fact]
    public void ComicStereoPrefetchWindowAndFullSbsLayout()
    {
        // Forward reading prefetches next spread first, then previous spread.
        Assert.Equal(new[] { 4, 5, 0, 1 }, ComicStereoRules.ResolvePrefetchIndices(2, 10, spread: true, stepDirection: 1));
        Assert.Equal(new[] { 0, 1, 4, 5 }, ComicStereoRules.ResolvePrefetchIndices(2, 10, spread: true, stepDirection: -1));
        Assert.Equal(new[] { 3, 1 }, ComicStereoRules.ResolvePrefetchIndices(2, 10, spread: false, stepDirection: 1));
        Assert.Equal(new[] { 1 }, ComicStereoRules.ResolvePrefetchIndices(0, 2, spread: false, stepDirection: 1));

        // Cache retention keeps [prevSpread .. nextSpread] and evicts out-of-window pages.
        Assert.True(ComicStereoRules.ShouldRetainCachedPage(0, currentPage: 2, spread: true));
        Assert.True(ComicStereoRules.ShouldRetainCachedPage(5, currentPage: 2, spread: true));
        Assert.False(ComicStereoRules.ShouldRetainCachedPage(6, currentPage: 2, spread: true));

        // RTL spread places Page0 on the right and Page1 on the left, with even Full-SBS dimensions.
        var rtlSpread = ComicStereoRules.ComputeStereoSurfaceLayout(
            1200, 1700, 1200, 1700, spread: true, rtl: true, slotWidth: 916f, viewportHeight: 1044f, maxTextureSize: 8192);
        Assert.Equal(2, rtlSpread.PageCount);
        Assert.True(rtlSpread.HasSeam);
        Assert.True(rtlSpread.Page0.CanvasX > rtlSpread.Page1.CanvasX);
        Assert.True(rtlSpread.Page0.NormX > rtlSpread.Page1.NormX);
        Assert.Equal(rtlSpread.EyeWidth * 2, rtlSpread.SbsWidth);
        Assert.Equal(0, rtlSpread.SbsWidth % 2);
        Assert.InRange(rtlSpread.SbsWidth, 128, ComicStereoRules.MaxSpreadEyeWidth * 2);

        // Single portrait page preserves portrait crispness up to MaxSingleEyeEdge without wasting spread width.
        var single = ComicStereoRules.ComputeStereoSurfaceLayout(
            1400, 2000, 0, 0, spread: false, rtl: false, slotWidth: 1820f, viewportHeight: 1044f, maxTextureSize: 8192);
        Assert.Equal(1, single.PageCount);
        Assert.False(single.HasSeam);
        Assert.Equal(1400, single.EyeWidth);
        Assert.Equal(2000, single.EyeHeight);
        Assert.Equal(2800, single.SbsWidth);

        // Low-res manga pages upscale cleanly up to 2048px for B3110 Mono2Stereo 3D mesh rasterization,
        // while high-res pages stay 1:1 (only padding +1px if odd) and spreads keep exact 1:1 vertical height.
        Assert.True(ComicStereoRules.ComputePicoMono2StereoInputSize(800, 1267, out int npuW, out int npuH));
        Assert.Equal(1294, npuW);
        Assert.Equal(2048, npuH);
        Assert.True(ComicStereoRules.ComputePicoMono2StereoInputSize(1601, 2001, out int hiW, out int hiH));
        Assert.Equal(1602, hiW);
        Assert.Equal(2002, hiH);
        var spreadNoShrink = ComicStereoRules.ComputeStereoSurfaceLayout(
            1290, 2048, 1290, 2048, spread: true, rtl: false, slotWidth: 916f, viewportHeight: 1044f, maxTextureSize: 8192);
        Assert.Equal(2048, spreadNoShrink.EyeHeight);
        Assert.Equal(0, spreadNoShrink.EyeWidth % 2);
        Assert.True(spreadNoShrink.EyeWidth >= 2580);
        var oddSingle = ComicStereoRules.ComputeStereoSurfaceLayout(
            800, 1267, 0, 0, spread: false, rtl: false, slotWidth: 1820f, viewportHeight: 1044f, maxTextureSize: 8192);
        Assert.Equal(800, oddSingle.EyeWidth);
        Assert.Equal(1268, oddSingle.EyeHeight);

        // Toolbar labels
        Assert.Equal("漫画 3D", ComicStereoRules.FormatToggleLabel(false, false, ComicStereoRoute.None));
        Assert.Equal("3D 准备中", ComicStereoRules.FormatToggleLabel(true, false, ComicStereoRoute.None));
        Assert.Equal("PC 3D", ComicStereoRules.FormatToggleLabel(true, true, ComicStereoRoute.PcSbs));
        Assert.Equal("端侧 3D", ComicStereoRules.FormatToggleLabel(true, true, ComicStereoRoute.OnDevice));
        Assert.Equal("来源·PC", ComicStereoRules.FormatSourceButtonLabel(ComicStereoSourcePreference.PcFirst, ComicStereoRoute.PcSbs, false));
        Assert.Equal("自动·端侧", ComicStereoRules.FormatSourceButtonLabel(ComicStereoSourcePreference.PcFirst, ComicStereoRoute.OnDevice, true));
        Assert.Equal("来源·端侧", ComicStereoRules.FormatSourceButtonLabel(ComicStereoSourcePreference.DeviceOnly, ComicStereoRoute.OnDevice, false));

        // Legacy 1.2.7 desktop lacks POST /api/spatial/photos/render: trip breaker on 404/405/501 upload errors,
        // never on AVM GET /api/spatial/photos/{id} or transient 429/500 errors.
        Assert.True(ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet: false, statusCode: 404));
        Assert.True(ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet: false, statusCode: 405));
        Assert.True(ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet: false, statusCode: 501));
        Assert.False(ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet: true, statusCode: 404));
        Assert.False(ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet: false, statusCode: 429));
        Assert.False(ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet: false, statusCode: 413));
        Assert.False(ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet: false, statusCode: 424));

        Assert.True(ComicStereoRules.IsLegacyDesktopForComicUpload(canUseRtx3D: true, spatialHealthKnown: true, photoUploadRenderSupported: false));
        Assert.False(ComicStereoRules.IsLegacyDesktopForComicUpload(canUseRtx3D: true, spatialHealthKnown: true, photoUploadRenderSupported: true));
        Assert.False(ComicStereoRules.IsLegacyDesktopForComicUpload(canUseRtx3D: true, spatialHealthKnown: false, photoUploadRenderSupported: false));
        Assert.False(ComicStereoRules.IsLegacyDesktopForComicUpload(canUseRtx3D: false, spatialHealthKnown: true, photoUploadRenderSupported: false));
    }
}
