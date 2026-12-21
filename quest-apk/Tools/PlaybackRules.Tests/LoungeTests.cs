using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using ABPlayer;
using Xunit;

public class LoungeTests
{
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
        Assert.True(LoungeRules.Webtoon("auto", new[] { 0f, 2.2f, 5f, 1f }));
        Assert.False(LoungeRules.Webtoon("auto", new[] { 1.5f, 1.6f, 6f }));
        Assert.False(LoungeRules.Webtoon("page", new[] { 3f }));
        Assert.True(LoungeRules.Webtoon("webtoon", Array.Empty<float>()));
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
}
