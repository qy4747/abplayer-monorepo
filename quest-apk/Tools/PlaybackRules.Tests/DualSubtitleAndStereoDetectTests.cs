using System;
using System.Collections.Generic;
using ABPlayer;
using Xunit;

public class DualSubtitleAndStereoDetectTests
{
    // ==================== Dual Subtitle Timing Offsets ====================

    [Theory]
    [InlineData(0, 0)]
    [InlineData(250, 250)]
    [InlineData(-250, -250)]
    [InlineData(30000, 30000)]
    [InlineData(-30000, -30000)]
    [InlineData(45000, 30000)]
    [InlineData(-99999, -30000)]
    public void OffsetClampStaysWithinBounds(int raw, int expected)
    {
        Assert.Equal(expected, DualSubtitleRules.ClampOffsetMs(raw));
    }

    [Fact]
    public void OffsetStepClampsSafelyWithoutOverflow()
    {
        Assert.Equal(250, DualSubtitleRules.StepOffsetMs(0, DualSubtitleRules.DefaultOffsetStepMs));
        Assert.Equal(-250, DualSubtitleRules.StepOffsetMs(0, -DualSubtitleRules.DefaultOffsetStepMs));
        Assert.Equal(100, DualSubtitleRules.StepOffsetMs(0, DualSubtitleRules.FineOffsetStepMs));
        Assert.Equal(DualSubtitleRules.MaxOffsetMs, DualSubtitleRules.StepOffsetMs(DualSubtitleRules.MaxOffsetMs, 250));
        Assert.Equal(DualSubtitleRules.MinOffsetMs, DualSubtitleRules.StepOffsetMs(DualSubtitleRules.MinOffsetMs, -250));
        Assert.Equal(DualSubtitleRules.MaxOffsetMs, DualSubtitleRules.StepOffsetMs(DualSubtitleRules.MaxOffsetMs, int.MaxValue));
        Assert.Equal(DualSubtitleRules.MinOffsetMs, DualSubtitleRules.StepOffsetMs(DualSubtitleRules.MinOffsetMs, int.MinValue));
    }

    [Theory]
    [InlineData(10000, 0, true, 10000)]
    [InlineData(10000, 500, true, 9500)]    // Positive offset delays cue -> query earlier timeline
    [InlineData(10000, -500, true, 10500)]  // Negative offset advances cue -> query later timeline
    [InlineData(200, 500, false, 0)]        // Negative effective time -> do NOT show 0ms cues early
    [InlineData(0, 500, false, 0)]
    [InlineData(499, 500, false, 0)]
    [InlineData(500, 500, true, 0)]         // Exact boundary: 500 - 500 = 0 -> valid
    [InlineData(-500, -100, true, 100)]     // Negative playback clamped to 0 first, then -(-100) = 100
    [InlineData(5000, 50000, false, 0)]     // Offset clamped to +30000 -> 5000 - 30000 < 0 -> false
    [InlineData(5000, -50000, true, 35000)] // Offset clamped to -30000 -> 5000 + 30000 = 35000
    public void TryComputeEffectiveQueryTimeMsHandlesNegativeAndBounds(long playbackMs, int offsetMs, bool expectedValid, long expectedMs)
    {
        bool ok = DualSubtitleRules.TryComputeEffectiveQueryTimeMs(playbackMs, offsetMs, out long effectiveMs);
        Assert.Equal(expectedValid, ok);
        Assert.Equal(expectedMs, effectiveMs);
        Assert.Equal(expectedMs, DualSubtitleRules.ComputeEffectiveQueryTimeMs(playbackMs, offsetMs));
    }

    [Fact]
    public void ZeroMsCueWithPositiveOffsetStaysHiddenUntilOffsetReached()
    {
        var cues = DualSubtitleRules.ParseTextCues(
            "1\n00:00:00,000 --> 00:00:01,000\nOpening line\n", ".srt");
        var prefix = DualSubtitleRules.BuildPrefixMaxEnd(cues);
        var linear = new List<ParsedSubtitleCue>();
        var indexed = new List<ParsedSubtitleCue>();

        foreach (long t in new[] { 0L, 200L, 499L, 1500L })
        {
            DualSubtitleRules.EvaluateActiveCues(cues, t, offsetMs: +500, linear);
            DualSubtitleRules.EvaluateActiveCuesIndexed(cues, prefix, t, offsetMs: +500, indexed);
            Assert.Empty(linear);
            Assert.Empty(indexed);
        }

        foreach (long t in new[] { 500L, 750L, 1499L })
        {
            DualSubtitleRules.EvaluateActiveCues(cues, t, offsetMs: +500, linear);
            DualSubtitleRules.EvaluateActiveCuesIndexed(cues, prefix, t, offsetMs: +500, indexed);
            Assert.Single(linear);
            Assert.Single(indexed);
            Assert.Equal("Opening line", linear[0].Text);
            Assert.Equal(linear[0].Ordinal, indexed[0].Ordinal);
        }
    }

    [Fact]
    public void IndexedAndLinearCueQueriesMatchAcrossOverlappingCuesAndOffsets()
    {
        string srt =
            "1\n00:00:00,000 --> 00:00:05,000\nLong background\n\n" +
            "2\n00:00:01,000 --> 00:00:02,000\nSpeaker A\n\n" +
            "3\n00:00:01,500 --> 00:00:03,500\nSpeaker B\n\n" +
            "4\n00:00:03,500 --> 00:00:04,000\nSpeaker C\n\n" +
            "5\n00:00:06,000 --> 00:00:07,000\nLater\n";
        var cues = DualSubtitleRules.ParseTextCues(srt, ".srt");
        var prefix = DualSubtitleRules.BuildPrefixMaxEnd(cues);
        var linear = new List<ParsedSubtitleCue>();
        var indexed = new List<ParsedSubtitleCue>();

        int[] offsets = { -1500, -250, 0, 250, 1500 };
        long[] times = { 0, 249, 250, 999, 1000, 1500, 2000, 3499, 3500, 4999, 5000, 6000, 7500 };

        foreach (int offset in offsets)
        {
            foreach (long t in times)
            {
                DualSubtitleRules.EvaluateActiveCues(cues, t, offset, linear);
                DualSubtitleRules.EvaluateActiveCuesIndexed(cues, prefix, t, offset, indexed);
                Assert.Equal(linear.Count, indexed.Count);
                for (int i = 0; i < linear.Count; i++)
                {
                    Assert.Equal(linear[i].Ordinal, indexed[i].Ordinal);
                    Assert.Equal(linear[i].Text, indexed[i].Text);
                }
            }
        }
    }

    [Theory]
    [InlineData(0, "0.0s")]
    [InlineData(250, "+0.25s")]
    [InlineData(-250, "-0.25s")]
    [InlineData(1000, "+1.0s")]
    [InlineData(-1500, "-1.5s")]
    [InlineData(100, "+0.1s")]
    [InlineData(-30000, "-30.0s")]
    public void FormatOffsetLabelProducesReadableStrings(int offsetMs, string expected)
    {
        Assert.Equal(expected, DualSubtitleRules.FormatOffsetLabel(offsetMs));
    }

    [Fact]
    public void IndependentPrimaryAndSecondaryOffsetsEvaluateSeparately()
    {
        var primaryTrack = DualSubtitleRules.ParseTextCues(
            "1\n00:00:10,000 --> 00:00:12,000\n你好世界\n", ".srt");
        var secondaryTrack = DualSubtitleRules.ParseTextCues(
            "1\n00:00:10,000 --> 00:00:12,000\nHello World\n", ".srt");

        var primaryHits = new List<ParsedSubtitleCue>();
        var secondaryHits = new List<ParsedSubtitleCue>();

        // Primary delayed by +1000ms (active at video 11s..13s), Secondary advanced by -1000ms (active at video 9s..11s).
        DualSubtitleRules.EvaluateActiveCues(primaryTrack, playbackMs: 9500, offsetMs: +1000, primaryHits);
        DualSubtitleRules.EvaluateActiveCues(secondaryTrack, playbackMs: 9500, offsetMs: -1000, secondaryHits);
        var at9500 = DualSubtitleRules.Compose(
            DualSubtitleRules.JoinCueText(primaryHits), "", DualSubtitleRules.JoinCueText(secondaryHits), hasSecondaryTrack: true);
        Assert.True(at9500.SecondaryOnly);
        Assert.Equal("", at9500.PrimaryLine);
        Assert.Equal("Hello World", at9500.SecondaryLine);

        // At 10900ms: primary effective=9900 (not yet), secondary effective=11900 (still active).
        DualSubtitleRules.EvaluateActiveCues(primaryTrack, playbackMs: 10900, offsetMs: +1000, primaryHits);
        DualSubtitleRules.EvaluateActiveCues(secondaryTrack, playbackMs: 10900, offsetMs: -1000, secondaryHits);
        Assert.Empty(primaryHits);
        Assert.Single(secondaryHits);

        // At 11500ms: primary effective=10500 (active), secondary effective=12500 (ended).
        DualSubtitleRules.EvaluateActiveCues(primaryTrack, playbackMs: 11500, offsetMs: +1000, primaryHits);
        DualSubtitleRules.EvaluateActiveCues(secondaryTrack, playbackMs: 11500, offsetMs: -1000, secondaryHits);
        var at11500 = DualSubtitleRules.Compose(
            DualSubtitleRules.JoinCueText(primaryHits), "", DualSubtitleRules.JoinCueText(secondaryHits), hasSecondaryTrack: true);
        Assert.True(at11500.HasPrimary);
        Assert.False(at11500.HasSecondary);
        Assert.Equal("你好世界", at11500.PrimaryLine);

        // With overlapping offsets (+250ms and -250ms), at 10500ms both are active simultaneously.
        DualSubtitleRules.EvaluateActiveCues(primaryTrack, playbackMs: 10500, offsetMs: +250, primaryHits);
        DualSubtitleRules.EvaluateActiveCues(secondaryTrack, playbackMs: 10500, offsetMs: -250, secondaryHits);
        var both = DualSubtitleRules.Compose(
            DualSubtitleRules.JoinCueText(primaryHits), "", DualSubtitleRules.JoinCueText(secondaryHits), hasSecondaryTrack: true);
        Assert.True(both.IsDualLine);
        Assert.Equal("你好世界", both.PrimaryLine);
        Assert.Equal("Hello World", both.SecondaryLine);
    }

    // ==================== Track Selection & Conflict Guards ====================

    [Fact]
    public void IdenticalTrackGuardPreventsDuplicateSelectionUnlessExplicitlyDetached()
    {
        Assert.False(DualSubtitleRules.CanSelectAsSecondary("bili:zh", "bili:zh"));
        Assert.False(DualSubtitleRules.CanSelectAsSecondary("bili:zh", "BILI:ZH"));
        Assert.True(DualSubtitleRules.CanSelectAsSecondary("bili:zh", "bili:en"));
        Assert.True(DualSubtitleRules.CanSelectAsSecondary("bili:zh", ""));
        Assert.True(DualSubtitleRules.CanSelectAsSecondary("bili:zh", "bili:zh", allowDuplicate: true));

        // Selecting same track as primary rejects duplicate and preserves previous valid secondary.
        var rejected = DualSubtitleRules.SelectSecondary("bili:zh", "bili:en", "bili:zh");
        Assert.True(rejected.RejectedDuplicate);
        Assert.Equal("bili:zh", rejected.PrimaryTrackKey);
        Assert.Equal("bili:en", rejected.SecondaryTrackKey);

        // Switching primary to the currently active secondary clears secondary due to conflict.
        var switched = DualSubtitleRules.SelectPrimary("bili:zh", "bili:en", "bili:en");
        Assert.True(switched.SecondaryClearedDueToConflict);
        Assert.Equal("bili:en", switched.PrimaryTrackKey);
        Assert.Equal("", switched.SecondaryTrackKey);
        Assert.False(switched.HasSecondary);

        // Explicitly detaching/clearing secondary turns it off cleanly.
        var off = DualSubtitleRules.SelectSecondary("bili:zh", "bili:en", "   ");
        Assert.False(off.RejectedDuplicate);
        Assert.False(off.HasSecondary);
        Assert.Equal("", off.SecondaryTrackKey);

        // Explicit duplicate opt-in works when caller sets allowDuplicate = true.
        var allowed = DualSubtitleRules.SelectSecondary("bili:zh", "", "bili:zh", allowDuplicate: true);
        Assert.False(allowed.RejectedDuplicate);
        Assert.Equal("bili:zh", allowed.SecondaryTrackKey);
    }

    [Fact]
    public void ComposePreservesSingleTrackBitForBitAndDeduplicatesDualMode()
    {
        // Single-track mode (secondary Off): bit-for-bit preservation even with raw spacing / identical translation.
        var single = DualSubtitleRules.Compose("  Hello  ", "  Hello  ", "Ignored", hasSecondaryTrack: false);
        Assert.False(single.IsDualTrackMode);
        Assert.False(single.WasDeduplicated);
        Assert.Equal("  Hello  ", single.PrimaryLine);
        Assert.Equal("  Hello  ", single.SecondaryLine);

        // Dual mode: distinct lines render both.
        var dual = DualSubtitleRules.Compose("你好", "", "Hello", hasSecondaryTrack: true);
        Assert.True(dual.IsDualTrackMode);
        Assert.True(dual.IsDualLine);
        Assert.False(dual.WasDeduplicated);
        Assert.Equal("你好", dual.PrimaryLine);
        Assert.Equal("Hello", dual.SecondaryLine);

        // Dual mode: identical text (ignoring case & extra spaces) deduplicates cleanly.
        var dedup = DualSubtitleRules.Compose("Hello   world", "", "  hello world ", hasSecondaryTrack: true);
        Assert.True(dedup.WasDeduplicated);
        Assert.Equal("Hello   world", dedup.PrimaryLine);
        Assert.Equal("", dedup.SecondaryLine);
        Assert.False(dedup.IsDualLine);

        // Dual mode: primary silent, secondary active -> secondary-only without blank primary gap.
        var secOnly = DualSubtitleRules.Compose("", "", "Background lyrics", hasSecondaryTrack: true);
        Assert.True(secOnly.SecondaryOnly);
        Assert.True(secOnly.HasAnyText);
        Assert.Equal("", secOnly.PrimaryLine);
        Assert.Equal("Background lyrics", secOnly.SecondaryLine);

        // Dual mode: secondary silent, primary bilingual translation falls back cleanly and marks fallback flag.
        var fallback = DualSubtitleRules.Compose("Bonjour", "你好", "", hasSecondaryTrack: true);
        Assert.True(fallback.IsDualLine);
        Assert.True(fallback.SecondaryFromPrimaryFallback);
        Assert.Equal("Bonjour", fallback.PrimaryLine);
        Assert.Equal("你好", fallback.SecondaryLine);
        Assert.False(dual.SecondaryFromPrimaryFallback);
    }

    [Fact]
    public void CrossOriginAuthHeaderGuardStripsSensitiveHeadersOnOriginMismatch()
    {
        const string media = "https://emby.local:8096/emby/Videos/42/stream.mkv";
        const string sameOriginSub = "https://emby.local:8096/emby/Videos/42/Subtitles/1/Stream.srt";
        const string crossHostSub = "https://cdn.other.example/sub/en.srt";
        const string crossPortSub = "https://emby.local:9000/sub/en.srt";
        const string downgradeSub = "http://emby.local:8096/emby/Videos/42/Subtitles/1/Stream.srt";

        string[] sensitive = { "X-Emby-Token", "X-MediaBrowser-Token", "Authorization", "Cookie", "X-Access-Token", "Proxy-Authorization" };
        foreach (string h in sensitive)
        {
            Assert.True(DualSubtitleRules.ShouldAttachSubtitleHeader(sameOriginSub, media, h));
            Assert.False(DualSubtitleRules.ShouldAttachSubtitleHeader(crossHostSub, media, h));
            Assert.False(DualSubtitleRules.ShouldAttachSubtitleHeader(crossPortSub, media, h));
            Assert.False(DualSubtitleRules.ShouldAttachSubtitleHeader(downgradeSub, media, h));
            Assert.False(DualSubtitleRules.ShouldAttachSubtitleHeader(sameOriginSub, "", h));
        }

        // Non-sensitive headers remain allowed across origins.
        Assert.True(DualSubtitleRules.ShouldAttachSubtitleHeader(crossHostSub, media, "Accept-Language"));
        Assert.True(DualSubtitleRules.ShouldAttachSubtitleHeader(crossHostSub, media, "User-Agent"));

        // HeaderScopeOrigin takes priority over VideoTrack.Urls (e.g. Emby base URL vs CDN video host).
        string origin = DualSubtitleRules.ResolveAuthorizedHeaderOrigin(
            headerScopeOrigin: "https://media.example",
            primaryVideoUrl: "https://cdn.example/video.mp4");
        Assert.Equal("https://media.example", origin);
        Assert.True(DualSubtitleRules.ShouldAttachSubtitleHeader("https://media.example/sub.srt", origin, "X-Emby-Token"));
        Assert.False(DualSubtitleRules.ShouldAttachSubtitleHeader("https://cdn.example/sub.srt", origin, "X-Emby-Token"));

        // Falls back to primaryVideoUrl when HeaderScopeOrigin is empty.
        string fallbackOrigin = DualSubtitleRules.ResolveAuthorizedHeaderOrigin("", "https://cdn.example/video.mp4");
        Assert.Equal("https://cdn.example/video.mp4", fallbackOrigin);
        Assert.True(DualSubtitleRules.ShouldAttachSubtitleHeader("https://cdn.example/sub.srt", fallbackOrigin, "Authorization"));
    }

    [Fact]
    public void DualVerticalBudgetNeverExceedsMaxContentHeight()
    {
        DualSubtitleRules.ComputeDualVerticalBudget(
            primaryPreferredH: 400f,
            secondaryPreferredH: 400f,
            maxContentHeight: 280f,
            lineGap: 6f,
            out float pBox,
            out float sBox);
        Assert.True(pBox > 0f && sBox > 0f);
        Assert.True(pBox + 6f + sBox <= 280.01f);

        // When one track is short and the other is tall, leftover budget is redistributed cleanly.
        DualSubtitleRules.ComputeDualVerticalBudget(
            primaryPreferredH: 50f,
            secondaryPreferredH: 300f,
            maxContentHeight: 280f,
            lineGap: 6f,
            out float pShort,
            out float sTall);
        Assert.Equal(50f, pShort, 3);
        Assert.Equal(224f, sTall, 3);
        Assert.True(pShort + 6f + sTall <= 280.01f);
    }

    [Theory]
    [InlineData("file:///sdcard/Movies/film.zh.srt", "", true)]
    [InlineData("https://example.com/sub/en.vtt?token=abc", "", true)]
    [InlineData("/dav/anime.ass", "", true)]
    [InlineData("episode.ssa", "", true)]
    [InlineData("https://emby.local/Subtitles/1/Stream", "application/x-subrip", true)]
    [InlineData("https://emby.local/Subtitles/2/Stream", "text/vtt", true)]
    [InlineData("https://emby.local/Subtitles/3/Stream", "text/x-ssa", true)]
    [InlineData("movie.pgs.sup", "", false)]
    [InlineData("movie.vob.sub", "", false)]
    [InlineData("movie.mp4", "video/mp4", false)]
    public void SupportedTextSubtitleFilterMatchesOnlyTextFormats(string uri, string mime, bool expected)
    {
        Assert.Equal(expected, DualSubtitleRules.IsSupportedTextSubtitle(uri, mime));
    }

    // ==================== SRT / WebVTT / ASS Parsing Edge Cases ====================

    [Fact]
    public void ParseSrtHandlesBomTagsEntitiesMissingBlankLinesAndInvalidCues()
    {
        string srt =
            "\uFEFF1\r\n" +
            "00:00:01,500 --> 00:00:04,250 X1:40 X2:600\r\n" +
            "<i>{\\an8}Hello &amp; welcome!</i>\r\n" +
            "<font color=\"#ffcc00\">Line 2 &lt;ok&gt;</font>\r\n" +
            "2\r\n" + // Missing blank separator line before cue #2
            "00:00:05,000 --> 00:00:05,000\r\n" + // Invalid zero-duration cue -> skipped
            "Should be skipped\r\n" +
            "\r\n" +
            "00:00:06.5 --> 00:00:08.05\r\n" + // Missing sequence number, dot separator, 1 & 2 fractional digits
            "x < y &nbsp; 'quote' &#39;end&#39;\r\n";

        var cues = DualSubtitleRules.ParseTextCues(srt, ".srt");
        Assert.Equal(2, cues.Count);

        Assert.Equal(1500L, cues[0].StartMs);
        Assert.Equal(4250L, cues[0].EndMs);
        Assert.Equal("Hello & welcome!\nLine 2 <ok>", cues[0].Text);

        Assert.Equal(6500L, cues[1].StartMs);
        Assert.Equal(8050L, cues[1].EndMs);
        Assert.Equal("x < y   'quote' 'end'", cues[1].Text);
    }

    [Fact]
    public void ParseVttSkipsCommentsStylesRegionsAndStripsVoiceTimestampTags()
    {
        string vtt =
            "\uFEFFWEBVTT - Demo Track\n" +
            "Kind: captions\n" +
            "Language: en\n\n" +
            "NOTE\n" +
            "This multi-line comment must be ignored.\n\n" +
            "STYLE\n" +
            "::cue { color: white; }\n\n" +
            "REGION\n" +
            "id:r1 width:40%\n\n" +
            "NOTE single-line comment\n\n" +
            "NOTEBOOK\n" + // Cue ID starting with NOTE must NOT be skipped as a NOTE comment!
            "01:02.500 --> 01:05.005 align:start line:90%\n" +
            "<v Alice><c.yellow>First</c> <01:03.200>line</v>\n\n" +
            "00:00:10.000 --> 00:00:12.000\n" + // Out of chronological order -> must be sorted first!
            "Earlier cue\n";

        var cues = DualSubtitleRules.ParseTextCues(vtt, "text/vtt");
        Assert.Equal(2, cues.Count);

        Assert.Equal(10000L, cues[0].StartMs);
        Assert.Equal(12000L, cues[0].EndMs);
        Assert.Equal("Earlier cue", cues[0].Text);

        Assert.Equal("NOTEBOOK", cues[1].Id);
        Assert.Equal(62500L, cues[1].StartMs);
        Assert.Equal(65005L, cues[1].EndMs);
        Assert.Equal("First line", cues[1].Text);
    }

    [Fact]
    public void ParseAssHandlesCustomFormatCommasOverrideTagsAndVectorDrawings()
    {
        string ass =
            "[Script Info]\n" +
            "Title: Anime Test\n" +
            "ScriptType: v4.00+\n\n" +
            "[Events]\n" +
            "Format: Marked, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
            "Comment: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,Ignored comment\n" +
            "Dialogue: 0,0:00:01.50,0:00:04.05,Default,,0,0,0,,{\\pos(320,240)\\fs40}Hello, world!\\NSecond\\hline\n" +
            "Dialogue: 0,0:00:05.00,0:00:07.00,Signs,,0,0,0,,{\\an7\\p1}m 0 0 l 100 0 100 100 0 100{\\p0}\n" +
            "Dialogue: 0,0:00:08.00,0:00:10.00,Signs,,0,0,0,,{\\p1}m 0 0 l 10 10{\\p0}Visible Sign\n";

        var cues = DualSubtitleRules.ParseTextCues(ass, ".ass");
        Assert.Equal(2, cues.Count);

        Assert.Equal(1500L, cues[0].StartMs);
        Assert.Equal(4050L, cues[0].EndMs);
        Assert.Equal("Hello, world!\nSecond line", cues[0].Text);

        Assert.Equal(8000L, cues[1].StartMs);
        Assert.Equal(10000L, cues[1].EndMs);
        Assert.Equal("Visible Sign", cues[1].Text);
    }

    [Fact]
    public void CueOrdinalsAreUniqueEvenWhenWebVttExplicitIdCollidesWithAutoNumber()
    {
        string vtt =
            "WEBVTT\n\n" +
            "2\n" +
            "00:00:01.000 --> 00:00:02.000\n" +
            "Explicit ID two\n\n" +
            "00:00:03.000 --> 00:00:04.000\n" +
            "Auto numbered two\n";

        var cues = DualSubtitleRules.ParseTextCues(vtt, ".vtt");
        Assert.Equal(2, cues.Count);
        Assert.Equal("2", cues[0].Id);
        Assert.Equal("2", cues[1].Id);
        Assert.NotEqual(cues[0].Ordinal, cues[1].Ordinal);
        Assert.Equal(1, cues[0].Ordinal);
        Assert.Equal(2, cues[1].Ordinal);
    }

    [Fact]
    public void UnclosedAngleAndBraceTagsStripInLinearTime()
    {
        string manyUnclosedSrt =
            "1\n00:00:01,000 --> 00:00:02,000\n" +
            new string('<', 20000) + new string('{', 20000) + "tail\n";
        var srtCues = DualSubtitleRules.ParseTextCues(manyUnclosedSrt, ".srt");
        Assert.Single(srtCues);
        Assert.EndsWith("tail", srtCues[0].Text, StringComparison.Ordinal);

        string manyUnclosedAss =
            "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n" +
            "Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,," + new string('{', 20000) + "end\n";
        var assCues = DualSubtitleRules.ParseTextCues(manyUnclosedAss, ".ass");
        Assert.Single(assCues);
        Assert.EndsWith("end", assCues[0].Text, StringComparison.Ordinal);

        // Strict O(n) even when 20,000 repeated '<' share a single trailing '>' (cached close index).
        string sharedTrailingAngle =
            "1\n00:00:01,000 --> 00:00:02,000\n" +
            new string('<', 20000) + ">tail\n";
        var sharedAngleCues = DualSubtitleRules.ParseTextCues(sharedTrailingAngle, ".srt");
        Assert.Single(sharedAngleCues);
        Assert.EndsWith(">tail", sharedAngleCues[0].Text, StringComparison.Ordinal);
    }

    // ==================== Stereo / VR Format Auto-Detection: Filename Tokens ====================

    [Theory]
    [InlineData("Avatar.2009.3D.HSBS.1080p.mkv", DetectedStereoFormat.FlatSbsHalf, 0, 1, 1, false)]
    [InlineData("Movie.Half-SBS.mkv", DetectedStereoFormat.FlatSbsHalf, 0, 1, 1, false)]
    [InlineData("Movie.FSBS.3840x1080.mkv", DetectedStereoFormat.FlatSbsFull, 0, 1, 2, false)]
    [InlineData("Movie.Full_SBS.mkv", DetectedStereoFormat.FlatSbsFull, 0, 1, 2, false)]
    [InlineData("Avatar.2009.3D.MVC.FSBS.mkv", DetectedStereoFormat.FlatSbsFull, 0, 1, 2, false)]
    [InlineData("Concert.3DH.mkv", DetectedStereoFormat.FlatSbsAuto, 0, 1, 0, false)]
    [InlineData("Concert.3D.SBS.mkv", DetectedStereoFormat.FlatSbsAuto, 0, 1, 0, false)]
    [InlineData("Clip_LR.mp4", DetectedStereoFormat.FlatSbsAuto, 0, 1, 0, false)]
    [InlineData("Clip_RL.mp4", DetectedStereoFormat.FlatSbsAuto, 0, 1, 0, true)]
    [InlineData("Movie.HTB.1080p.mkv", DetectedStereoFormat.FlatTbHalf, 0, 2, 1, false)]
    [InlineData("Movie.Half-OU.mkv", DetectedStereoFormat.FlatTbHalf, 0, 2, 1, false)]
    [InlineData("Movie.Full-TB.mkv", DetectedStereoFormat.FlatTbFull, 0, 2, 2, false)]
    [InlineData("Movie.3DV.mkv", DetectedStereoFormat.FlatTbAuto, 0, 2, 0, false)]
    [InlineData("Movie.3D.OU.mkv", DetectedStereoFormat.FlatTbAuto, 0, 2, 0, false)]
    [InlineData("Movie.3D.AB.mkv", DetectedStereoFormat.FlatTbAuto, 0, 2, 0, false)]
    [InlineData("Beach_VR180.mp4", DetectedStereoFormat.Vr180Sbs, 1, 1, 0, false)]
    [InlineData("Beach_180x180_LR.mp4", DetectedStereoFormat.Vr180Sbs, 1, 1, 0, false)]
    [InlineData("Scene_180_RL.mp4", DetectedStereoFormat.Vr180Sbs, 1, 1, 0, true)]
    [InlineData("Scene_FISHEYE180.mp4", DetectedStereoFormat.Vr180Sbs, 1, 1, 0, false)]
    [InlineData("Scene_MKX200_6K.mp4", DetectedStereoFormat.Vr180Sbs, 1, 1, 0, false)]
    [InlineData("Clip_VR180_TB.mp4", DetectedStereoFormat.Vr180Tb, 1, 2, 0, false)]
    [InlineData("Clip_VR180_MONO.mp4", DetectedStereoFormat.Vr180Mono, 1, 0, 0, false)]
    [InlineData("demo.360TB.mp4", DetectedStereoFormat.Vr360Tb, 2, 2, 0, false)]
    [InlineData("demo.180TB.mp4", DetectedStereoFormat.Vr180Tb, 1, 2, 0, false)]
    [InlineData("demo.180MONO.mp4", DetectedStereoFormat.Vr180Mono, 1, 0, 0, false)]
    [InlineData("demo.180SBS.mp4", DetectedStereoFormat.Vr180Sbs, 1, 1, 0, false)]
    [InlineData("demo.360SBS.mp4", DetectedStereoFormat.Vr360Sbs, 2, 1, 0, false)]
    [InlineData("demo.VR180TB.mp4", DetectedStereoFormat.Vr180Tb, 1, 2, 0, false)]
    [InlineData("demo.VR360TB.mp4", DetectedStereoFormat.Vr360Tb, 2, 2, 0, false)]
    [InlineData("demo.VR180MONO.mp4", DetectedStereoFormat.Vr180Mono, 1, 0, 0, false)]
    [InlineData("demo.VR360MONO.mp4", DetectedStereoFormat.Vr360Mono, 2, 0, 0, false)]
    [InlineData("demo.VR180SBS.mp4", DetectedStereoFormat.Vr180Sbs, 1, 1, 0, false)]
    [InlineData("demo.VR360SBS.mp4", DetectedStereoFormat.Vr360Sbs, 2, 1, 0, false)]
    [InlineData("demo.180RL.mp4", DetectedStereoFormat.Vr180Sbs, 1, 1, 0, true)]
    [InlineData("demo.360AB.mp4", DetectedStereoFormat.Vr360Tb, 2, 2, 0, false)]
    [InlineData("Space_VR360.mp4", DetectedStereoFormat.Vr360Mono, 2, 0, 0, false)]
    [InlineData("City_EQUIRECT.mp4", DetectedStereoFormat.Vr360Mono, 2, 0, 0, false)]
    [InlineData("Tour_360x180.mp4", DetectedStereoFormat.Vr360Mono, 2, 0, 0, false)]
    [InlineData("Tour_360_SBS.mp4", DetectedStereoFormat.Vr360Sbs, 2, 1, 0, false)]
    [InlineData("Tour_360_TB.mp4", DetectedStereoFormat.Vr360Tb, 2, 2, 0, false)]
    [InlineData("Tour_360_OU.mp4", DetectedStereoFormat.Vr360Tb, 2, 2, 0, false)]
    [InlineData("[4K60帧左右3D] RESCENE《With》", DetectedStereoFormat.FlatSbsAuto, 0, 1, 0, false)]
    [InlineData("全高清 上下3D 测试", DetectedStereoFormat.FlatTbAuto, 0, 2, 0, false)]
    public void FilenameTokensDetectExpectedStereoAndVrFormats(
        string filename,
        DetectedStereoFormat expectedFormat,
        int expectedProj,
        int expectedLayout,
        int expectedPacking,
        bool expectedSwapped)
    {
        var res = StereoAutoDetectRules.Detect(filename);
        Assert.Equal(StereoDetectSignalSource.Filename, res.SignalSource);
        Assert.Equal(expectedFormat, res.Format);
        Assert.Equal(expectedProj, res.ProjectionCode);
        Assert.Equal(expectedLayout, res.StereoLayout);
        Assert.Equal(expectedPacking, res.PackingCode);
        Assert.Equal(expectedSwapped, res.EyesSwapped);
        Assert.True(res.Confidence >= 0.85f);

        // API contract: DecomposeFormat(res.Format) MUST stay consistent with result fields.
        StereoAutoDetectRules.DecomposeFormat(res.Format, out int p, out int l, out int pk, out string pn, out string sn);
        Assert.Equal(p, res.ProjectionCode);
        Assert.Equal(l, res.StereoLayout);
        Assert.Equal(pk, res.PackingCode);
        Assert.Equal(pn, res.ProjectionName);
        Assert.Equal(sn, res.StereoModeName);
    }

    [Theory]
    [InlineData("Avatar.2009.2160p.UHD.BluRay.x265.HDR.mkv")]
    [InlineData("Breaking.Bad.S01E02.1080p.WEB-DL.H264.mkv")]
    [InlineData("Movie.2024.1080p.BluRay.mkv")]
    [InlineData("Video.3600kbps.1800p.2024.mp4")]
    [InlineData("Clear.World.Early.Bird.Girl.URL.Ctrl.mp4")]
    [InlineData("About.YouTube.Sound.House.2TB.HDD.mp4")]
    [InlineData("ABPlayer.Demo.360p.mp4")]
    [InlineData("Episode 180.mkv")]
    [InlineData("Episode_180.mkv")]
    [InlineData("Episode_360.mkv")]
    [InlineData("AB.Test.1080p.mp4")]
    [InlineData("VR180/ordinary.mp4")]
    [InlineData("movies\\VR360_HSBS\\ordinary.mkv")]
    [InlineData("Avatar.2009.3D.MVC.mkv")]
    [InlineData("Demo.FS3D.1080p.mkv")]
    [InlineData("180 Days of Summer (2024).mkv")]
    [InlineData("Xbox 360 Review.mp4")]
    [InlineData("3D.Printing.Tutorial.1080p.mp4")]
    [InlineData("https://cdn.example.com/360cloud/vr180_folder/Normal.Movie.1080p.mp4?sig=180")]
    public void FilenameFalsePositiveTrapsStayFlat2D(string filename)
    {
        var res = StereoAutoDetectRules.Detect(filename, videoWidth: 1920, videoHeight: 1080);
        Assert.Equal(DetectedStereoFormat.Flat2D, res.Format);
        Assert.Equal(StereoDetectSignalSource.Default, res.SignalSource);
        Assert.Equal(0, res.ProjectionCode);
        Assert.Equal(0, res.StereoLayout);
        Assert.False(res.IsStereo);
        Assert.False(res.IsVr);
    }

    // ==================== Aspect-Ratio Heuristic Boundaries ====================

    [Fact]
    public void AspectRatioHeuristicIsOffByDefault()
    {
        var res32x9 = StereoAutoDetectRules.Detect("untagged_movie.mkv", videoWidth: 3840, videoHeight: 1080);
        var res2to1 = StereoAutoDetectRules.Detect("untagged_clip.mp4", videoWidth: 5760, videoHeight: 2880);
        Assert.Equal(DetectedStereoFormat.Flat2D, res32x9.Format);
        Assert.Equal(StereoDetectSignalSource.Default, res32x9.SignalSource);
        Assert.Equal(DetectedStereoFormat.Flat2D, res2to1.Format);
        Assert.Equal(StereoDetectSignalSource.Default, res2to1.SignalSource);
    }

    [Theory]
    [InlineData(1920, 1080)] // 16:9 HD
    [InlineData(3840, 2160)] // 16:9 4K
    [InlineData(2560, 1080)] // 21:9
    [InlineData(3840, 1606)] // 2.39:1 Cinemascope MUST stay Flat2D!
    [InlineData(1920, 804)]  // 2.39:1 Cinemascope 1080p MUST stay Flat2D!
    [InlineData(3840, 1600)] // 2.40:1 MUST stay Flat2D!
    [InlineData(3840, 1392)] // 2.76:1 Ultra Panavision MUST stay Flat2D!
    [InlineData(1920, 960)]  // 2:1 below 2880px width threshold MUST stay Flat2D!
    [InlineData(1080, 1920)] // Portrait Shorts/vertical MUST stay Flat2D!
    [InlineData(2048, 2048)] // 1:1 square MUST stay Flat2D!
    public void AspectRatioHeuristicPreservesNormalAndCinemascopeFlat2D(int w, int h)
    {
        var opts = new StereoAutoDetectOptions { EnableAspectRatioHeuristic = true };
        var res = StereoAutoDetectRules.Detect("Cinema.Movie.mkv", w, h, options: opts);
        Assert.Equal(DetectedStereoFormat.Flat2D, res.Format);
        Assert.Equal(StereoDetectSignalSource.Default, res.SignalSource);
    }

    [Fact]
    public void AspectRatioHeuristicDetects32x9FullSbsAndHighRes2To1WhenEnabled()
    {
        var opts = new StereoAutoDetectOptions { EnableAspectRatioHeuristic = true };

        var fullSbs = StereoAutoDetectRules.Detect("movie.mkv", 3840, 1080, options: opts);
        Assert.Equal(StereoDetectSignalSource.AspectRatio, fullSbs.SignalSource);
        Assert.Equal(DetectedStereoFormat.FlatSbsFull, fullSbs.Format);
        Assert.Equal(2, fullSbs.PackingCode);

        var twoToOneDefault = StereoAutoDetectRules.Detect("clip.mp4", 5760, 2880, options: opts);
        Assert.Equal(StereoDetectSignalSource.AspectRatio, twoToOneDefault.SignalSource);
        Assert.Equal(DetectedStereoFormat.Vr180Sbs, twoToOneDefault.Format);

        var opts360 = new StereoAutoDetectOptions
        {
            EnableAspectRatioHeuristic = true,
            TwoToOneFallbackFormat = DetectedStereoFormat.Vr360Mono
        };
        var twoToOne360 = StereoAutoDetectRules.Detect("clip.mp4", 3840, 1920, options: opts360);
        Assert.Equal(StereoDetectSignalSource.AspectRatio, twoToOne360.SignalSource);
        Assert.Equal(DetectedStereoFormat.Vr360Mono, twoToOne360.Format);

        // Exact 2:1 boundary epsilon check: 2940x1500 (1.96) and 3060x1500 (2.04) behave consistently.
        var lowerBound = StereoAutoDetectRules.Detect("clip.mp4", 2940, 1500, options: opts);
        var upperBound = StereoAutoDetectRules.Detect("clip.mp4", 3060, 1500, options: opts);
        Assert.Equal(StereoDetectSignalSource.AspectRatio, lowerBound.SignalSource);
        Assert.Equal(StereoDetectSignalSource.AspectRatio, upperBound.SignalSource);
        Assert.Equal(DetectedStereoFormat.Vr180Sbs, lowerBound.Format);
        Assert.Equal(DetectedStereoFormat.Vr180Sbs, upperBound.Format);

        var outsideLower = StereoAutoDetectRules.Detect("clip.mp4", 2930, 1500, options: opts);
        var outsideUpper = StereoAutoDetectRules.Detect("clip.mp4", 3070, 1500, options: opts);
        Assert.Equal(DetectedStereoFormat.Flat2D, outsideLower.Format);
        Assert.Equal(DetectedStereoFormat.Flat2D, outsideUpper.Format);

        // Explicit 2D filename tag MUST block aspect-ratio heuristic from overriding!
        var explicit2D = StereoAutoDetectRules.Detect("Netflix.Show.2D.mkv", 3840, 1920, options: opts);
        Assert.Equal(StereoDetectSignalSource.Filename, explicit2D.SignalSource);
        Assert.Equal(DetectedStereoFormat.Flat2D, explicit2D.Format);
    }

    // ==================== Frame Luma Similarity Probe ====================

    static byte[] BuildRichEyePattern(int w, int h, int seedOffset = 0)
    {
        var eye = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double nx = (double)(x + seedOffset) / w;
                double ny = (double)y / h;
                double v = 0.50
                    + 0.24 * Math.Sin(nx * 11.3 + ny * 4.7)
                    + 0.18 * Math.Cos(ny * 9.1 - nx * 3.2)
                    + ((x / 5 + y / 4) % 2 == 0 ? 0.08 : -0.08);
                // Asymmetric bright circle in upper-left quadrant so top!=bottom and left!=right inside one eye
                double dx = nx - 0.28, dy = ny - 0.30;
                if (dx * dx + dy * dy < 0.03) v += 0.22;
                eye[y * w + x] = (byte)Math.Clamp((int)Math.Round(v * 255.0), 12, 245);
            }
        }
        return eye;
    }

    static byte[] BuildSyntheticSbsFrame(int width, int height, int disparityPx = 1, int noiseAmp = 3)
    {
        int halfW = width / 2;
        byte[] left = BuildRichEyePattern(halfW, height);
        var frame = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < halfW; x++)
            {
                frame[y * width + x] = left[y * halfW + x];
                int sx = Math.Clamp(x + disparityPx, 0, halfW - 1);
                int noise = ((x * 7 + y * 13) % (noiseAmp * 2 + 1)) - noiseAmp;
                frame[y * width + halfW + x] = (byte)Math.Clamp(left[y * halfW + sx] + noise, 0, 255);
            }
        }
        return frame;
    }

    static byte[] BuildSyntheticTbFrame(int width, int height, int disparityPx = 1, int noiseAmp = 3)
    {
        int halfH = height / 2;
        byte[] top = BuildRichEyePattern(width, halfH);
        var frame = new byte[width * height];
        for (int y = 0; y < halfH; y++)
        {
            for (int x = 0; x < width; x++)
            {
                frame[y * width + x] = top[y * width + x];
                int sx = Math.Clamp(x + disparityPx, 0, width - 1);
                int noise = ((x * 11 + y * 5) % (noiseAmp * 2 + 1)) - noiseAmp;
                frame[(halfH + y) * width + x] = (byte)Math.Clamp(top[y * width + sx] + noise, 0, 255);
            }
        }
        return frame;
    }

    [Fact]
    public void FrameProbeDetectsSyntheticSbsAndTbAndRejects2DAndDarkOrStripedFrames()
    {
        const int w = 64, h = 36;

        // 0. Integer overflow guard: 65536 * 65536 overflows 32-bit int to 0 -> MUST safely return invalid_frame!
        var tinyBuf = new byte[16];
        var tinyFloat = new float[16];
        var overflowByte = StereoAutoDetectRules.AnalyzeFrameLuma(tinyBuf, 65536, 65536);
        var overflowFloat = StereoAutoDetectRules.AnalyzeFrameLuma(tinyFloat, 65536, 65536);
        Assert.Equal(0, overflowByte.DetectedStereoLayout);
        Assert.Equal("invalid_frame", overflowByte.Reason);
        Assert.Equal(0, overflowFloat.DetectedStereoLayout);
        Assert.Equal("invalid_frame", overflowFloat.Reason);

        // 1. Synthetic SBS (with 1px stereo disparity + light noise) -> SBS
        byte[] sbs = BuildSyntheticSbsFrame(w, h, disparityPx: 1, noiseAmp: 3);
        var sbsRes = StereoAutoDetectRules.AnalyzeFrameLuma(sbs, w, h);
        Assert.Equal(1, sbsRes.DetectedStereoLayout);
        Assert.False(sbsRes.IsUniformOrDark);
        Assert.True(sbsRes.Confidence >= 0.80f);
        Assert.True(sbsRes.SbsScore > sbsRes.TbScore + 0.12f);

        // Float [0..1] overload agrees with byte overload
        var sbsFloat = new float[sbs.Length];
        for (int i = 0; i < sbs.Length; i++) sbsFloat[i] = sbs[i] / 255f;
        var sbsFloatRes = StereoAutoDetectRules.AnalyzeFrameLuma(sbsFloat, w, h);
        Assert.Equal(1, sbsFloatRes.DetectedStereoLayout);

        // 2. Synthetic TB with horizontal X-axis stereo disparity (1px and 2px) -> TB
        foreach (int dx in new[] { 1, 2 })
        {
            byte[] tb = BuildSyntheticTbFrame(w, h, disparityPx: dx, noiseAmp: 3);
            var tbRes = StereoAutoDetectRules.AnalyzeFrameLuma(tb, w, h);
            Assert.Equal(2, tbRes.DetectedStereoLayout);
            Assert.False(tbRes.IsUniformOrDark);
            Assert.True(tbRes.Confidence >= 0.80f);
            Assert.True(tbRes.TbScore > tbRes.SbsScore + 0.12f);
        }

        // 3. Normal rich 2D frame (left and right halves depict different regions) -> 2D
        byte[] flat2d = BuildRichEyePattern(w, h);
        var flatRes = StereoAutoDetectRules.AnalyzeFrameLuma(flat2d, w, h);
        Assert.Equal(0, flatRes.DetectedStereoLayout);
        Assert.False(flatRes.HasStereoDetection);

        // 4. Dark / black intro frame -> rejected
        var dark = new byte[w * h];
        for (int i = 0; i < dark.Length; i++) dark[i] = (byte)(i % 4);
        var darkRes = StereoAutoDetectRules.AnalyzeFrameLuma(dark, w, h);
        Assert.Equal(0, darkRes.DetectedStereoLayout);
        Assert.True(darkRes.IsUniformOrDark);
        Assert.Equal("dark_frame", darkRes.Reason);

        // 5. Uniform solid gray frame -> rejected
        var gray = new byte[w * h];
        Array.Fill(gray, (byte)128);
        var grayRes = StereoAutoDetectRules.AnalyzeFrameLuma(gray, w, h);
        Assert.Equal(0, grayRes.DetectedStereoLayout);
        Assert.True(grayRes.IsUniformOrDark);
        Assert.Equal("uniform_frame", grayRes.Reason);

        // 6. Horizontal & vertical 1D stripe traps -> rejected (low 2D texture)
        var horizStripes = new byte[w * h];
        var vertStripes = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                horizStripes[y * w + x] = (byte)((y % 6 < 3) ? 210 : 40);
                vertStripes[y * w + x] = (byte)((x % 8 < 4) ? 210 : 40);
            }
        var hStripeRes = StereoAutoDetectRules.AnalyzeFrameLuma(horizStripes, w, h);
        Assert.Equal(0, hStripeRes.DetectedStereoLayout);
        Assert.Equal("low_2d_texture", hStripeRes.Reason);
        var vStripeRes = StereoAutoDetectRules.AnalyzeFrameLuma(vertStripes, w, h);
        Assert.Equal(0, vStripeRes.DetectedStereoLayout);
        Assert.Equal("low_2d_texture", vStripeRes.Reason);

        // 7. 2x2 tiled wallpaper (both SBS and TB equally high) -> rejected as ambiguous
        byte[] quad = BuildRichEyePattern(w / 2, h / 2);
        var tiled = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                tiled[y * w + x] = quad[(y % (h / 2)) * (w / 2) + (x % (w / 2))];
        var tiledRes = StereoAutoDetectRules.AnalyzeFrameLuma(tiled, w, h);
        Assert.Equal(0, tiledRes.DetectedStereoLayout);
        Assert.Equal("ambiguous_repeating_pattern", tiledRes.Reason);
    }

    // ==================== Priority Chain: Manual > Filename > FrameProbe > AspectRatio > Default ====================

    [Fact]
    public void PriorityOrderManualAlwaysWinsThenFilenameThenFrameProbeThenAspectRatio()
    {
        byte[] sbsFrame = BuildSyntheticSbsFrame(64, 36);
        var allOn = new StereoAutoDetectOptions
        {
            EnableFilenameDetection = true,
            EnableFrameProbe = true,
            EnableAspectRatioHeuristic = true
        };

        // 1. Manual override ALWAYS wins even against VR360 filename + SBS frame + 32:9 aspect!
        var manual = StereoAutoDetectRules.Detect(
            filename: "Tour_VR360_TB.mp4",
            videoWidth: 3840,
            videoHeight: 1080,
            hasManualOverride: true,
            manualFormat: DetectedStereoFormat.Flat2D,
            options: allOn,
            frameLuma: sbsFrame,
            frameWidth: 64,
            frameHeight: 36);
        Assert.Equal(StereoDetectSignalSource.Manual, manual.SignalSource);
        Assert.Equal(DetectedStereoFormat.Flat2D, manual.Format);
        Assert.Equal(1f, manual.Confidence);
        Assert.Equal("manual_override", manual.Reason);

        // 2. Filename beats FrameProbe & AspectRatio (filename HTB beats SBS frame & 32:9 aspect)
        var byName = StereoAutoDetectRules.Detect(
            filename: "Movie.HTB.1080p.mkv",
            videoWidth: 3840,
            videoHeight: 1080,
            options: allOn,
            frameLuma: sbsFrame,
            frameWidth: 64,
            frameHeight: 36);
        Assert.Equal(StereoDetectSignalSource.Filename, byName.SignalSource);
        Assert.Equal(DetectedStereoFormat.FlatTbHalf, byName.Format);

        // 3. FrameProbe beats AspectRatio on untagged filename (SBS frame on 5760x2880 -> Vr180Sbs via FrameProbe)
        var byFrame = StereoAutoDetectRules.Detect(
            filename: "untagged_video.mp4",
            videoWidth: 5760,
            videoHeight: 2880,
            options: allOn,
            frameLuma: sbsFrame,
            frameWidth: 64,
            frameHeight: 36);
        Assert.Equal(StereoDetectSignalSource.FrameProbe, byFrame.SignalSource);
        Assert.Equal(DetectedStereoFormat.Vr180Sbs, byFrame.Format);

        // 4. AspectRatio catches untagged 32:9 when frame probe is dark/inconclusive
        var dark = new byte[64 * 36];
        var byAspect = StereoAutoDetectRules.Detect(
            filename: "untagged_wide.mkv",
            videoWidth: 3840,
            videoHeight: 1080,
            options: allOn,
            frameLuma: dark,
            frameWidth: 64,
            frameHeight: 36);
        Assert.Equal(StereoDetectSignalSource.AspectRatio, byAspect.SignalSource);
        Assert.Equal(DetectedStereoFormat.FlatSbsFull, byAspect.Format);

        // 5. ManualEyesSwapped is preserved on TB as well as SBS, and cleared on Flat2D.
        var manualTbSwap = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
        {
            HasManualOverride = true,
            ManualFormat = DetectedStereoFormat.FlatTbHalf,
            ManualEyesSwapped = true
        });
        Assert.Equal(StereoDetectSignalSource.Manual, manualTbSwap.SignalSource);
        Assert.True(manualTbSwap.EyesSwapped);

        var manual2D = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
        {
            HasManualOverride = true,
            ManualFormat = DetectedStereoFormat.Flat2D,
            ManualEyesSwapped = true
        });
        Assert.False(manual2D.EyesSwapped);
    }
}
