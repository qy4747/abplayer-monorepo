using System;
using System.Collections.Generic;
using ABPlayer;
using Xunit;

public class LoadingAndChapterRulesTests
{
    // -------------------------------------------------------------------------
    // Byte-rate sliding window & transfer speed / HUD formatting
    // -------------------------------------------------------------------------

    [Fact]
    public void SlidingWindowTracksThroughputAndDropsToZeroWhenStalled()
    {
        var meter = new ByteRateSlidingWindow();
        Assert.False(meter.HasMeasurement);
        Assert.Equal(0L, meter.GetBytesPerSecond(1000L));

        // 11 steady chunks of 100 KiB every 100ms across 1000..2000ms:
        // Steady-state 1-second sliding window (10 buckets: 1100..2000) holds exactly 1,024,000 B/s.
        for (int i = 0; i <= 10; i++)
            meter.RecordBytes(102_400L, 1000L + i * 100L);

        Assert.True(meter.HasMeasurement);
        Assert.Equal(1_126_400L, meter.TotalBytes);
        Assert.Equal(2000L, meter.LastByteProgressMs);
        Assert.Equal(1_024_000L, meter.GetBytesPerSecond(2050L));

        // Advance 500ms with no bytes: 5 buckets remain in the 1s window.
        Assert.Equal(512_000L, meter.GetBytesPerSecond(2550L));

        // Advance past 1000ms with no bytes: rate drops to 0 while HasMeasurement remains true.
        Assert.Equal(0L, meter.GetBytesPerSecond(3100L));
        Assert.True(meter.HasMeasurement);

        meter.Reset();
        Assert.False(meter.HasMeasurement);
        Assert.Equal(0L, meter.TotalBytes);
        Assert.Equal(-1L, meter.LastByteProgressMs);
    }

    [Fact]
    public void SlidingWindowSmoothlyScalesWarmupWithinFirstSecond()
    {
        var meter = new ByteRateSlidingWindow();
        meter.RecordBytes(250_000L, 5000L);
        meter.RecordBytes(250_000L, 5400L);
        // 500,000 bytes over 500 ms -> 1,000,000 B/s.
        Assert.Equal(1_000_000L, meter.GetBytesPerSecond(5500L));
    }

    [Theory]
    [InlineData(0L, false, "")]
    [InlineData(0L, true, "0 B/s")]
    [InlineData(512L, true, "512 B/s")]
    [InlineData(839_680L, true, "820 KB/s")]
    [InlineData(4_404_019L, true, "4.2 MB/s")]
    public void FormatTransferSpeedFormatsUnitsCleanly(long bps, bool hasMeasurement, string expected)
    {
        Assert.Equal(expected, PlaybackLoadingRules.FormatTransferSpeed(bps, hasMeasurement));
    }

    [Fact]
    public void FormatHudLineMatchesStageElapsedAndSpeedConventions()
    {
        Assert.Equal("", PlaybackLoadingRules.FormatHudLine(PlaybackLoadingSnapshot.Idle));
        Assert.Equal("", PlaybackLoadingRules.FormatHudLine(PlaybackLoadingSnapshot.Ready));

        var connecting = new PlaybackLoadingSnapshot(
            PlaybackLoadingStage.Connecting, elapsedWaitMs: 3200L, bytesPerSec: 0L, hasByteMeasurement: false);
        Assert.Equal("连接中 · 3s", PlaybackLoadingRules.FormatHudLine(connecting));

        var reading = new PlaybackLoadingSnapshot(
            PlaybackLoadingStage.ReadingMedia, elapsedWaitMs: 8400L, bytesPerSec: 4_404_019L, hasByteMeasurement: true);
        Assert.Equal("读取媒体 · 8s · 4.2 MB/s", PlaybackLoadingRules.FormatHudLine(reading));

        var buffering = new PlaybackLoadingSnapshot(
            PlaybackLoadingStage.Buffering, elapsedWaitMs: 5100L, bytesPerSec: 839_680L, hasByteMeasurement: true, isSeekOrRebuffer: true);
        Assert.Equal("缓冲中 · 5s · 820 KB/s", PlaybackLoadingRules.FormatHudLine(buffering));

        var stalledAfterBytes = new PlaybackLoadingSnapshot(
            PlaybackLoadingStage.Buffering, elapsedWaitMs: 12_000L, bytesPerSec: 0L, hasByteMeasurement: true, isSeekOrRebuffer: true);
        Assert.Equal("缓冲中 · 12s · 0 B/s", PlaybackLoadingRules.FormatHudLine(stalledAfterBytes));

        var paused = new PlaybackLoadingSnapshot(
            PlaybackLoadingStage.Buffering, elapsedWaitMs: 15_000L, bytesPerSec: 0L, hasByteMeasurement: true, isPaused: true);
        Assert.Equal("已暂停 · 缓冲中", PlaybackLoadingRules.FormatHudLine(paused));
    }

    // -------------------------------------------------------------------------
    // Active-flow stall timeout watchdog
    // -------------------------------------------------------------------------

    [Fact]
    public void InitialOpenHardTimeoutFiresAt60SecondsWhenStalled()
    {
        var before = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: true, isPaused: false, waitStartMs: 1000L, stallAnchorMs: 1000L,
            lastByteProgressMs: -1L, hasByteProgressInWait: false, nowMs: 60_999L);
        Assert.False(before.IsTimedOut);
        Assert.Equal(1L, before.RemainingTimeoutMs);

        var atLimit = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: true, isPaused: false, waitStartMs: 1000L, stallAnchorMs: 1000L,
            lastByteProgressMs: -1L, hasByteProgressInWait: false, nowMs: 61_000L);
        Assert.True(atLimit.IsTimedOut);
        Assert.Equal(60_000L, atLimit.ElapsedWaitMs);
        Assert.Equal(0L, atLimit.RemainingTimeoutMs);
    }

    [Fact]
    public void SeekOrRebufferHardTimeoutFiresAt30SecondsWhenStalled()
    {
        var before = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: false, isPaused: false, waitStartMs: 50_000L, stallAnchorMs: 50_000L,
            lastByteProgressMs: 49_000L, hasByteProgressInWait: false, nowMs: 79_999L);
        Assert.False(before.IsTimedOut);

        // Stale bytes from before waitStartMs (49_000 < 50_000) must NOT extend seek deadline.
        var atLimit = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: false, isPaused: false, waitStartMs: 50_000L, stallAnchorMs: 50_000L,
            lastByteProgressMs: 49_000L, hasByteProgressInWait: true, nowMs: 80_000L);
        Assert.True(atLimit.IsTimedOut);
        Assert.False(atLimit.IsTimeoutExtended);
    }

    [Fact]
    public void ActiveFlowExtendsDeadlinePast60sAnd30sWhileBytesKeepArriving()
    {
        // Slow cloud drive on initial open: 90s elapsed, last byte 800ms ago -> must NOT time out!
        var slowOpen = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: true, isPaused: false, waitStartMs: 1000L, stallAnchorMs: 1000L,
            lastByteProgressMs: 90_200L, hasByteProgressInWait: true, nowMs: 91_000L);
        Assert.False(slowOpen.IsTimedOut);
        Assert.True(slowOpen.IsTimeoutExtended);
        Assert.True(slowOpen.IsActivelyFlowing);
        Assert.Equal(90_000L, slowOpen.ElapsedWaitMs);
        Assert.Equal(800L, slowOpen.StalledForMs);

        // If the slow stream truly stalls at 90_200ms, it gets a full 60s grace from last byte progress.
        var stalledLater = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: true, isPaused: false, waitStartMs: 1000L, stallAnchorMs: 1000L,
            lastByteProgressMs: 90_200L, hasByteProgressInWait: true, nowMs: 150_199L);
        Assert.False(stalledLater.IsTimedOut);

        var timedOutAfterStop = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: true, isPaused: false, waitStartMs: 1000L, stallAnchorMs: 1000L,
            lastByteProgressMs: 90_200L, hasByteProgressInWait: true, nowMs: 150_200L);
        Assert.True(timedOutAfterStop.IsTimedOut);
        Assert.True(timedOutAfterStop.IsTimeoutExtended);

        // Slow seek/rebuffer: 45s elapsed with ongoing bytes -> extended, not timed out.
        var slowSeek = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: false, isPaused: false, waitStartMs: 10_000L, stallAnchorMs: 10_000L,
            lastByteProgressMs: 54_500L, hasByteProgressInWait: true, nowMs: 55_000L);
        Assert.False(slowSeek.IsTimedOut);
        Assert.True(slowSeek.IsTimeoutExtended);
        Assert.True(slowSeek.IsActivelyFlowing);
    }

    [Fact]
    public void PausedStateNeverTriggersStallTimeout()
    {
        var pausedInitial = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: true, isPaused: true, waitStartMs: 0L, stallAnchorMs: 0L,
            lastByteProgressMs: -1L, hasByteProgressInWait: false, nowMs: 600_000L);
        Assert.False(pausedInitial.IsTimedOut);
        Assert.Equal(PlaybackLoadingRules.InitialOpenStallTimeoutMs, pausedInitial.RemainingTimeoutMs);

        var pausedRebuffer = PlaybackLoadingRules.EvaluateStallTimeout(
            isInitialOpen: false, isPaused: true, waitStartMs: 10_000L, stallAnchorMs: 10_000L,
            lastByteProgressMs: -1L, hasByteProgressInWait: false, nowMs: 900_000L);
        Assert.False(pausedRebuffer.IsTimedOut);
        Assert.Equal(PlaybackLoadingRules.SeekRebufferStallTimeoutMs, pausedRebuffer.RemainingTimeoutMs);
    }

    // -------------------------------------------------------------------------
    // Error sanitization, classification & telemetry JSON parsing
    // -------------------------------------------------------------------------

    [Fact]
    public void ErrorSanitizerNeverLeaksSignedUrlsTokensOrCookies()
    {
        string leaky = "HTTP 403 failed for https://cdn.example.com/v/123.m3u8?sign=abc999&token=secret_tok " +
                       "X-Emby-Token=embySecret123 Authorization=Bearer eyJhbGciOiJIUzI1NiJ9 Cookie=SESSDATA=xyz789";
        string clean = PlaybackLoadingRules.SanitizeErrorText(leaky, 200);

        Assert.DoesNotContain("cdn.example.com", clean);
        Assert.DoesNotContain("abc999", clean);
        Assert.DoesNotContain("secret_tok", clean);
        Assert.DoesNotContain("embySecret123", clean);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", clean);
        Assert.DoesNotContain("xyz789", clean);
        Assert.Contains("[已隐藏地址]", clean);

        // Emby quoted MediaBrowser Token="..." and multi-segment Cookie header values must be redacted.
        string embyHeader = "Authorization: MediaBrowser Client=\"ABPlayer\", Device=\"Quest\", Token=\"emby_quoted_secret_99\"";
        string cleanEmby = PlaybackLoadingRules.SanitizeErrorText(embyHeader, 200);
        Assert.DoesNotContain("emby_quoted_secret_99", cleanEmby);
        Assert.Contains("Token=\"[已隐藏]\"", cleanEmby);

        string multiCookie = "HTTP 403 Cookie: a=1; SESSDATA=super_secret_cookie; bili_jct=csrf_secret_42 failed";
        string cleanCookie = PlaybackLoadingRules.SanitizeErrorText(multiCookie, 200);
        Assert.DoesNotContain("super_secret_cookie", cleanCookie);
        Assert.DoesNotContain("csrf_secret_42", cleanCookie);
        Assert.Contains("failed", cleanCookie);
    }

    [Theory]
    [InlineData("HTTP_401:ERROR_CODE_IO_BAD_HTTP_STATUS", "认证已失效 (401)")]
    [InlineData("HTTP_403:ERROR_CODE_IO_BAD_HTTP_STATUS", "无访问权限 (403)")]
    [InlineData("HTTP_404:ERROR_CODE_IO_BAD_HTTP_STATUS", "资源不存在 (404)")]
    [InlineData("HTTP_502:ERROR_CODE_IO_BAD_HTTP_STATUS", "服务器异常 (502)")]
    [InlineData("LOAD_TIMEOUT_INITIAL", "加载超时")]
    [InlineData("LOAD_TIMEOUT_REBUFFER", "缓冲超时")]
    [InlineData("SSLHandshakeException", "安全连接失败")]
    [InlineData("ERROR_CODE_DECODING_FORMAT_UNSUPPORTED", "视频解码失败")]
    [InlineData("ERROR_CODE_PARSING_CONTAINER_MALFORMED", "媒体格式不支持")]
    public void ClassifyErrorMapsCommonMediaAndNetworkErrors(string code, string expectedCategory)
    {
        PlaybackLoadingRules.ClassifyError(code, out string category, out string detail);
        Assert.Equal(expectedCategory, category);
        Assert.False(string.IsNullOrWhiteSpace(detail));
    }

    [Fact]
    public void ParseTelemetryJsonHandlesNormalAndSanitizedErrorPayloads()
    {
        string json = "{\"stage\":\"Buffering\",\"elapsedMs\":5200,\"bytesPerSec\":839680,\"totalBytes\":4194304," +
                      "\"lastByteMs\":5000,\"lastByteAgoMs\":200,\"hasSpeed\":true,\"rebuffer\":true," +
                      "\"paused\":false,\"extended\":false,\"remainingMs\":29800,\"errCode\":\"\",\"errCat\":\"\",\"errDetail\":\"\"}";

        Assert.True(PlaybackLoadingRules.TryParseTelemetryJson(json, out var snap));
        Assert.Equal(PlaybackLoadingStage.Buffering, snap.Stage);
        Assert.Equal(5200L, snap.ElapsedWaitMs);
        Assert.Equal(839680L, snap.BytesPerSec);
        Assert.Equal(4194304L, snap.TotalMediaBytes);
        Assert.True(snap.HasByteMeasurement);
        Assert.True(snap.IsSeekOrRebuffer);
        Assert.False(snap.IsPaused);
        Assert.Equal(29800L, snap.RemainingTimeoutMs);
        Assert.Equal("缓冲中 · 5s · 820 KB/s", PlaybackLoadingRules.FormatHudLine(snap));

        string errJson = "{\"stage\":\"Error\",\"errCode\":\"HTTP_403\",\"errCat\":\"无访问权限 (403)\"," +
                         "\"errDetail\":\"failed https://secret.nas/a.mp4?api_key=TOPSECRET\"}";
        Assert.True(PlaybackLoadingRules.TryParseTelemetryJson(errJson, out var errSnap));
        Assert.Equal(PlaybackLoadingStage.Error, errSnap.Stage);
        Assert.DoesNotContain("TOPSECRET", errSnap.ErrorDetail);
        Assert.DoesNotContain("secret.nas", errSnap.ErrorDetail);

        Assert.False(PlaybackLoadingRules.TryParseTelemetryJson("{invalid", out _));
    }

    // -------------------------------------------------------------------------
    // Emby / Jellyfin Chapters JSON & URL Rules
    // -------------------------------------------------------------------------

    [Fact]
    public void ParseChaptersJsonSortsPreservesImageIndexAndFindsByPosition()
    {
        string itemJson = @"{
          ""Id"": ""item-99"",
          ""RunTimeTicks"": 12000000000,
          ""Chapters"": [
            { ""StartPositionTicks"": 6000000000, ""Name"": ""高潮"", ""ImageTag"": ""tag2"" },
            { ""StartPositionTicks"": 0, ""Name"": ""片头"", ""ImageTag"": ""tag0"" },
            { ""StartPositionTicks"": 3000000000, ""Name"": """", ""ImageTag"": ""tag1"" }
          ]
        }";

        var chapters = EmbyChapterRules.ParseChaptersJson(itemJson);
        Assert.Equal(3, chapters.Count);

        // Sorted ascending by StartPositionMs while preserving server array ImageIndex!
        Assert.Equal(0L, chapters[0].StartPositionMs);
        Assert.Equal(300_000L, chapters[0].EndPositionMs);
        Assert.Equal("片头", chapters[0].Name);
        Assert.Equal(1, chapters[0].ImageIndex);
        Assert.Equal("tag0", chapters[0].ImageTag);

        Assert.Equal(300_000L, chapters[1].StartPositionMs);
        Assert.Equal(600_000L, chapters[1].EndPositionMs);
        Assert.Equal("章节 2", chapters[1].Name);
        Assert.Equal(2, chapters[1].ImageIndex);

        Assert.Equal(600_000L, chapters[2].StartPositionMs);
        Assert.Equal(1_200_000L, chapters[2].EndPositionMs);
        Assert.Equal("高潮", chapters[2].Name);
        Assert.Equal(0, chapters[2].ImageIndex);

        Assert.True(EmbyChapterRules.TryFindChapterAt(chapters, 0L, out var ch0));
        Assert.Equal("片头", ch0.Name);

        Assert.True(EmbyChapterRules.TryFindChapterAt(chapters, 299_999L, out var ch0End));
        Assert.Equal("片头", ch0End.Name);

        Assert.True(EmbyChapterRules.TryFindChapterAt(chapters, 300_000L, out var ch1));
        Assert.Equal("章节 2", ch1.Name);

        Assert.True(EmbyChapterRules.TryFindChapterAt(chapters, 950_000L, out var ch2));
        Assert.Equal("高潮", ch2.Name);
    }

    [Fact]
    public void TryFindChapterAtReturnsFalseBeforeFirstChapterStart()
    {
        string json = @"[ { ""StartPositionTicks"": 150000000, ""Name"": ""Intro"" } ]";
        var chapters = EmbyChapterRules.ParseChaptersJson(json);
        Assert.Single(chapters);
        Assert.False(EmbyChapterRules.TryFindChapterAt(chapters, 5000L, out _));
        Assert.True(EmbyChapterRules.TryFindChapterAt(chapters, 15_000L, out var ch));
        Assert.Equal("Intro", ch.Name);
    }

    [Fact]
    public void EmbyMediaKeyAndThumbnailUrlHelpersAreCleanAndAuthFree()
    {
        Assert.True(EmbyChapterRules.TryParseEmbyMediaKey("emby|emby:srv1:item42", out string s1, out string i1));
        Assert.Equal("srv1", s1);
        Assert.Equal("item42", i1);

        Assert.True(EmbyChapterRules.TryParseEmbyMediaKey("emby:srv2:abc", out string s2, out string i2));
        Assert.Equal("srv2", s2);
        Assert.Equal("abc", i2);

        Assert.False(EmbyChapterRules.TryParseEmbyMediaKey("bilibili|BV1xx411c7mD", out _, out _));

        string chUrl = EmbyRules.BuildChapterImageUrl("https://nas.test/emby/", "item42", 3, "t9", 320);
        Assert.Equal("https://nas.test/emby/Items/item42/Images/Chapter/3?format=jpg&quality=88&maxWidth=320&tag=t9", chUrl);
        Assert.DoesNotContain("api_key", chUrl, StringComparison.OrdinalIgnoreCase);

        string tpUrl = EmbyRules.BuildTrickplayTileUrl("https://jf.test/", "item42", 320, 4, "ms-1");
        Assert.Equal("https://jf.test/Videos/item42/Trickplay/320/4.jpg?mediaSourceId=ms-1", tpUrl);

        string bifUrl = EmbyRules.BuildBifUrl("https://nas.test/emby", "item42", 320, "ms-1");
        Assert.Equal("https://nas.test/emby/Videos/item42/index.bif?width=320&mediaSourceId=ms-1", bifUrl);
    }

    // -------------------------------------------------------------------------
    // Roku .bif binary fixture parsing & bounds safety
    // -------------------------------------------------------------------------

    [Fact]
    public void ParseValidBifFixtureResolvesExactJpegByteRangesByTimestamp()
    {
        var payloads = new[]
        {
            new byte[] { 0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9 },
            new byte[] { 0xFF, 0xD8, 0x03, 0x04, 0x05, 0x06, 0xFF, 0xD9 },
            new byte[] { 0xFF, 0xD8, 0x07, 0xFF, 0xD9 }
        };
        // Multiplier = 10_000 ms (10s per unit), timestamps 0, 1, 2 -> 0ms, 10000ms, 20000ms.
        byte[] bif = BuildBifFixture(version: 0, multiplierMs: 10_000, timestamps: new uint[] { 0, 1, 2 }, payloads: payloads);

        Assert.True(EmbyChapterRules.TryParseBif(bif, out var index));
        Assert.Equal(0, index.Version);
        Assert.Equal(3, index.ImageCount);
        Assert.Equal(10_000L, index.TimestampMultiplierMs);

        Assert.True(index.TryGetFrameAt(0L, out var f0));
        Assert.Equal(0, f0.Index);
        Assert.Equal(payloads[0].Length, f0.Length);
        Assert.Equal(payloads[0], Slice(bif, f0.Offset, f0.Length));

        Assert.True(index.TryGetFrameAt(14_500L, out var f1));
        Assert.Equal(1, f1.Index);
        Assert.Equal(10_000L, f1.TimestampMs);
        Assert.Equal(payloads[1], Slice(bif, f1.Offset, f1.Length));

        Assert.True(index.TryGetFrameAt(99_000L, out var f2));
        Assert.Equal(2, f2.Index);
        Assert.Equal(20_000L, f2.TimestampMs);
        Assert.Equal(payloads[2], Slice(bif, f2.Offset, f2.Length));
    }

    [Fact]
    public void ParseBifDefaultsZeroMultiplierTo1000Ms()
    {
        byte[] bif = BuildBifFixture(0, 0, new uint[] { 0, 5 }, new[] { new byte[] { 1, 2 }, new byte[] { 3, 4, 5 } });
        Assert.True(EmbyChapterRules.TryParseBif(bif, out var index));
        Assert.Equal(1000L, index.TimestampMultiplierMs);
        Assert.Equal(5000L, index.Frames[1].TimestampMs);
    }

    [Fact]
    public void ParseBifRejectsCorruptMagicVersionTruncatedAndOutOfBoundsFixtures()
    {
        byte[] valid = BuildBifFixture(0, 1000, new uint[] { 0, 1 }, new[] { new byte[] { 1, 2, 3 }, new byte[] { 4, 5 } });

        // Wrong magic
        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] = 0x00;
        Assert.False(EmbyChapterRules.TryParseBif(badMagic, out _));

        // Unsupported version
        byte[] badVersion = (byte[])valid.Clone();
        WriteUInt32LE(badVersion, 8, 2u);
        Assert.False(EmbyChapterRules.TryParseBif(badVersion, out _));

        // Truncated file (cuts off payload referenced by sentinel)
        byte[] truncated = Slice(valid, 0, valid.Length - 1);
        Assert.False(EmbyChapterRules.TryParseBif(truncated, out _));

        // Bad sentinel timestamp
        byte[] badSentinel = (byte[])valid.Clone();
        WriteUInt32LE(badSentinel, 64 + 2 * 8, 0x12345678u);
        Assert.False(EmbyChapterRules.TryParseBif(badSentinel, out _));

        // Offset pointing inside header/index table
        byte[] overlappingOffset = (byte[])valid.Clone();
        WriteUInt32LE(overlappingOffset, 64 + 4, 16u);
        Assert.False(EmbyChapterRules.TryParseBif(overlappingOffset, out _));

        // Non-monotonic offsets (frame 1 offset < frame 0 offset)
        byte[] reversedOffsets = (byte[])valid.Clone();
        uint off0 = BitConverter.ToUInt32(reversedOffsets, 64 + 4);
        WriteUInt32LE(reversedOffsets, 64 + 8 + 4, off0 - 1u);
        Assert.False(EmbyChapterRules.TryParseBif(reversedOffsets, out _));

        // Zero-length BIF frame (startOff == endOff) must be rejected.
        byte[] zeroLenFrame = BuildBifFixture(0, 1000, new uint[] { 0, 1 }, new[] { Array.Empty<byte>(), new byte[] { 4, 5 } });
        Assert.False(EmbyChapterRules.TryParseBif(zeroLenFrame, out _));

        // Oversized single BIF frame (> MaxBifFrameBytes = 2 MiB) must be rejected (header-only check).
        byte[] oversizedFrame = BuildBifFixture(0, 1000, new uint[] { 0 }, new[] { new byte[] { 1, 2 } });
        uint baseOff = BitConverter.ToUInt32(oversizedFrame, 64 + 4);
        WriteUInt32LE(oversizedFrame, 64 + 8 + 4, baseOff + (uint)EmbyChapterRules.MaxBifFrameBytes + 1u);
        Assert.False(EmbyChapterRules.TryParseBif(oversizedFrame, out _, requireFullFileBounds: false));

        // Too small / null
        Assert.False(EmbyChapterRules.TryParseBif(null, out _));
        Assert.False(EmbyChapterRules.TryParseBif(new byte[32], out _));
    }

    // -------------------------------------------------------------------------
    // Jellyfin Trickplay JSON & Unity UV Rect calculation
    // -------------------------------------------------------------------------

    [Fact]
    public void ParseTrickplaySelectsPreferredSourceAndBestWidthAndComputesUnityUvRect()
    {
        string json = @"{
          ""Id"": ""jf-item"",
          ""Trickplay"": {
            ""src-a"": {
              ""160"": { ""Width"": 160, ""Height"": 90, ""TileWidth"": 10, ""TileHeight"": 10, ""ThumbnailCount"": 120, ""Interval"": 10000, ""Bandwidth"": 50000 },
              ""320"": { ""Width"": 320, ""Height"": 180, ""TileWidth"": 10, ""TileHeight"": 5, ""ThumbnailCount"": 120, ""Interval"": 10000, ""Bandwidth"": 120000 },
              ""640"": { ""Width"": 640, ""Height"": 360, ""TileWidth"": 5, ""TileHeight"": 5, ""ThumbnailCount"": 120, ""Interval"": 10000, ""Bandwidth"": 300000 }
            },
            ""src-b"": {
              ""480"": { ""Width"": 480, ""Height"": 270, ""TileWidth"": 4, ""TileHeight"": 4, ""ThumbnailCount"": 20, ""Interval"": 5000, ""Bandwidth"": 200000 }
            }
          }
        }";

        Assert.True(EmbyChapterRules.TryParseTrickplayJson(json, "src-a", targetWidth: 320, out var info));
        Assert.Equal("src-a", info.MediaSourceId);
        Assert.Equal(320, info.Width);
        Assert.Equal(180, info.Height);
        Assert.Equal(10, info.TileWidth);
        Assert.Equal(5, info.TileHeight);
        Assert.Equal(120, info.ThumbnailCount);
        Assert.Equal(10_000L, info.IntervalMs);

        // First thumbnail (0ms): tile 0, col 0, row 0 (top-left in JPEG -> uvY = 1 - 1/5 = 0.8 in Unity).
        Assert.True(EmbyChapterRules.TryResolveTrickplayTile(info, 0L, out var first));
        Assert.Equal(0, first.TileIndex);
        Assert.Equal(0, first.Col);
        Assert.Equal(0, first.Row);
        Assert.Equal(0f, first.UvX, 5);
        Assert.Equal(0.8f, first.UvY, 5);
        Assert.Equal(0.1f, first.UvWidth, 5);
        Assert.Equal(0.2f, first.UvHeight, 5);

        // Thumb #49 (490s): last cell on tile 0 (col=9, row=4 -> bottom-right -> uvY = 0.0).
        Assert.True(EmbyChapterRules.TryResolveTrickplayTile(info, 495_000L, out var lastOnTile0));
        Assert.Equal(0, lastOnTile0.TileIndex);
        Assert.Equal(9, lastOnTile0.Col);
        Assert.Equal(4, lastOnTile0.Row);
        Assert.Equal(0.9f, lastOnTile0.UvX, 5);
        Assert.Equal(0.0f, lastOnTile0.UvY, 5);

        // Thumb #53 (530s): tile 1 (50 per tile), indexInTile=3 -> col=3, row=0 -> uvX=0.3, uvY=0.8.
        Assert.True(EmbyChapterRules.TryResolveTrickplayTile(info, 530_000L, out var onTile1));
        Assert.Equal(1, onTile1.TileIndex);
        Assert.Equal(3, onTile1.Col);
        Assert.Equal(0, onTile1.Row);
        Assert.Equal(0.3f, onTile1.UvX, 5);
        Assert.Equal(0.8f, onTile1.UvY, 5);

        // Clamp beyond total thumbnail count (index 119 -> tile 2, inTile 19 -> col 9, row 1 -> uvY=0.6).
        Assert.True(EmbyChapterRules.TryResolveTrickplayTile(info, 9_999_000L, out var clamped));
        Assert.Equal(119, clamped.ThumbnailIndex);
        Assert.Equal(2, clamped.TileIndex);
        Assert.Equal(9, clamped.Col);
        Assert.Equal(1, clamped.Row);
        Assert.Equal(0.6f, clamped.UvY, 5);

        // Preferred source "src-b" selects 480 width.
        Assert.True(EmbyChapterRules.TryParseTrickplayJson(json, "src-b", targetWidth: 320, out var infoB));
        Assert.Equal("src-b", infoB.MediaSourceId);
        Assert.Equal(480, infoB.Width);

        // Strict mediaSourceId match: unknown preferred source MUST return false instead of silently picking another edition.
        Assert.False(EmbyChapterRules.TryParseTrickplayJson(json, "src-missing-4k", targetWidth: 320, out _));

        // Empty preferredMediaSourceId falls back to first valid source.
        Assert.True(EmbyChapterRules.TryParseTrickplayJson(json, "", targetWidth: 320, out var infoAny));
        Assert.True(infoAny.IsValid);

        // Dimension overflow / excessive tile grid pixels must be rejected without wrapping positive.
        string overflowJson = @"{
          ""Trickplay"": {
            ""src-bad"": {
              ""320"": { ""Width"": 320, ""Height"": 180, ""TileWidth"": 65536, ""TileHeight"": 65537, ""ThumbnailCount"": 10, ""Interval"": 10000 }
            }
          }
        }";
        Assert.False(EmbyChapterRules.TryParseTrickplayJson(overflowJson, "src-bad", targetWidth: 320, out _));

        var overflowInfo = new EmbyTrickplayInfo
        {
            Width = 320, Height = 180, TileWidth = 65536, TileHeight = 65537, ThumbnailCount = 10, IntervalMs = 10000
        };
        Assert.False(overflowInfo.IsValid);
        Assert.False(EmbyChapterRules.TryResolveTrickplayTile(overflowInfo, 1000L, out _));
    }

    // -------------------------------------------------------------------------
    // Bounded LRU Cache eviction & teardown cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public void BoundedLruCacheEnforcesCapacityRecencyByteBudgetAndEvictionCallbacks()
    {
        var evicted = new List<string>();
        var cache = new BoundedLruCache<string, string>(
            maxEntries: 3,
            maxTotalBytes: 1000L,
            comparer: StringComparer.Ordinal,
            onEvict: (k, v) => evicted.Add(k + ":" + v));

        cache.Set("a", "1", 300L);
        cache.Set("b", "2", 300L);
        cache.Set("c", "3", 300L);
        Assert.Equal(3, cache.Count);
        Assert.Equal(900L, cache.TotalBytes);

        // Touch "a" so "b" becomes least recently used.
        Assert.True(cache.TryGet("a", out string valA));
        Assert.Equal("1", valA);

        // Adding "d" (300B) exceeds both count (4 > 3) and bytes (1200 > 1000) -> evicts "b" first.
        cache.Set("d", "4", 300L);
        Assert.Equal(3, cache.Count);
        Assert.False(cache.ContainsKey("b"));
        Assert.True(cache.ContainsKey("a"));
        Assert.Contains("b:2", evicted);

        // Byte budget eviction: inserting 750B forces evicting oldest entries until <= 1000B.
        Assert.True(cache.Set("big", "5", 750L));
        Assert.True(cache.TotalBytes <= 1000L);
        Assert.True(cache.ContainsKey("big"));

        // Single oversized entry (> maxTotalBytes = 1000B) MUST be rejected and never breach TotalBytes.
        long bytesBeforeReject = cache.TotalBytes;
        int countBeforeReject = cache.Count;
        Assert.False(cache.Set("too_huge", "99", 1001L));
        Assert.False(cache.ContainsKey("too_huge"));
        Assert.Equal(bytesBeforeReject, cache.TotalBytes);
        Assert.Equal(countBeforeReject, cache.Count);

        // Clear invokes onEvict for all remaining entries (matching Texture2D.Destroy cleanup).
        int beforeClear = evicted.Count;
        int remaining = cache.Count;
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0L, cache.TotalBytes);
        Assert.Equal(beforeClear + remaining, evicted.Count);
    }

    // -------------------------------------------------------------------------
    // Pre-decode image header dimension probe (JPEG / PNG / WebP)
    // -------------------------------------------------------------------------

    [Fact]
    public void PreDecodeImageHeaderProbeParsesJpegPngWebpAndRejectsBombs()
    {
        const int MaxDim = EmbyChapterRules.MaxDecodedTextureDimension;
        const long MaxPx = EmbyChapterRules.MaxDecodedTexturePixels;
        const long MaxBytes = 24L * 1024L * 1024L;

        // 1. JPEG SOF0 with leading APP0 segment and non-zero buffer offset (simulating BIF slice).
        byte[] jpegNormal = BuildJpegHeaderFixture(320, 180, sofMarker: 0xC0);
        byte[] paddedBuf = new byte[16 + jpegNormal.Length];
        Buffer.BlockCopy(jpegNormal, 0, paddedBuf, 16, jpegNormal.Length);
        Assert.True(EmbyChapterRules.ValidateImageBytesForDecode(
            paddedBuf, 16, jpegNormal.Length, MaxDim, MaxPx, MaxBytes, out int jw, out int jh));
        Assert.Equal(320, jw);
        Assert.Equal(180, jh);

        // 2. JPEG SOF2 (progressive) 3200x1800 Trickplay sheet (~21.97 MiB RGBA32 <= 24 MiB) -> allowed.
        byte[] jpegSheet = BuildJpegHeaderFixture(3200, 1800, sofMarker: 0xC2);
        Assert.True(EmbyChapterRules.ValidateImageBytesForDecode(
            jpegSheet, 0, jpegSheet.Length, MaxDim, MaxPx, MaxBytes, out int sw, out int sh));
        Assert.Equal(3200, sw);
        Assert.Equal(1800, sh);

        // 3. JPEG decompression bomb (4096x4096 = 64 MiB > 24 MiB, and 8192x2048 > MaxDim) -> rejected pre-decode!
        byte[] jpegBomb4k = BuildJpegHeaderFixture(4096, 4096, sofMarker: 0xC0);
        Assert.True(EmbyChapterRules.TryReadImageDimensions(jpegBomb4k, 0, jpegBomb4k.Length, out int bw, out int bh));
        Assert.Equal(4096, bw);
        Assert.Equal(4096, bh);
        Assert.False(EmbyChapterRules.ValidateImageBytesForDecode(
            jpegBomb4k, 0, jpegBomb4k.Length, MaxDim, MaxPx, MaxBytes, out _, out _));

        byte[] jpegBombWide = BuildJpegHeaderFixture(8192, 1024, sofMarker: 0xC0);
        Assert.False(EmbyChapterRules.ValidateImageBytesForDecode(
            jpegBombWide, 0, jpegBombWide.Length, MaxDim, MaxPx, MaxBytes, out _, out _));

        // 4. PNG IHDR (valid + oversized bomb rejected).
        byte[] pngOk = BuildPngHeaderFixture(640, 360);
        Assert.True(EmbyChapterRules.ValidateImageBytesForDecode(
            pngOk, 0, pngOk.Length, MaxDim, MaxPx, MaxBytes, out int pw, out int ph));
        Assert.Equal(640, pw);
        Assert.Equal(360, ph);

        byte[] pngBomb = BuildPngHeaderFixture(16384, 16384);
        Assert.False(EmbyChapterRules.ValidateImageBytesForDecode(
            pngBomb, 0, pngBomb.Length, MaxDim, MaxPx, MaxBytes, out _, out _));

        // 5. WebP VP8 (lossy), VP8L (lossless), VP8X (extended).
        byte[] webpVp8 = BuildWebpVp8Fixture(480, 270);
        Assert.True(EmbyChapterRules.TryReadImageDimensions(webpVp8, 0, webpVp8.Length, out int w1, out int h1));
        Assert.Equal(480, w1);
        Assert.Equal(270, h1);

        byte[] webpVp8l = BuildWebpVp8lFixture(320, 180);
        Assert.True(EmbyChapterRules.TryReadImageDimensions(webpVp8l, 0, webpVp8l.Length, out int w2, out int h2));
        Assert.Equal(320, w2);
        Assert.Equal(180, h2);

        byte[] webpVp8x = BuildWebpVp8xFixture(1920, 1080);
        Assert.True(EmbyChapterRules.ValidateImageBytesForDecode(
            webpVp8x, 0, webpVp8x.Length, MaxDim, MaxPx, MaxBytes, out int w3, out int h3));
        Assert.Equal(1920, w3);
        Assert.Equal(1080, h3);

        byte[] webpBomb = BuildWebpVp8xFixture(6000, 4000);
        Assert.False(EmbyChapterRules.ValidateImageBytesForDecode(
            webpBomb, 0, webpBomb.Length, MaxDim, MaxPx, MaxBytes, out _, out _));

        // 6. Corrupt / truncated / unknown binary rejected safely.
        Assert.False(EmbyChapterRules.TryReadImageDimensions(new byte[] { 0x00, 0x01, 0x02, 0x03 }, 0, 4, out _, out _));
        Assert.False(EmbyChapterRules.TryReadImageDimensions(Slice(pngOk, 0, 18), 0, 18, out _, out _));
        Assert.False(EmbyChapterRules.TryReadImageDimensions(Slice(jpegNormal, 0, 10), 0, 10, out _, out _));
    }

    static byte[] BuildJpegHeaderFixture(int width, int height, byte sofMarker)
    {
        // SOI (2) + APP0 (2 + 6) + padding FF + SOF (2 + 11) + EOI (2)
        return new byte[]
        {
            0xFF, 0xD8,
            0xFF, 0xE0, 0x00, 0x06, 0x4A, 0x46, 0x49, 0x46,
            0xFF, 0xFF, sofMarker, 0x00, 0x0B, 0x08,
            (byte)((height >> 8) & 0xFF), (byte)(height & 0xFF),
            (byte)((width >> 8) & 0xFF), (byte)(width & 0xFF),
            0x01, 0x01, 0x11, 0x00,
            0xFF, 0xD9
        };
    }

    static byte[] BuildPngHeaderFixture(int width, int height)
    {
        var buf = new byte[33];
        byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        Buffer.BlockCopy(sig, 0, buf, 0, 8);
        buf[11] = 13; // IHDR length
        buf[12] = (byte)'I'; buf[13] = (byte)'H'; buf[14] = (byte)'D'; buf[15] = (byte)'R';
        buf[16] = (byte)((width >> 24) & 0xFF); buf[17] = (byte)((width >> 16) & 0xFF);
        buf[18] = (byte)((width >> 8) & 0xFF); buf[19] = (byte)(width & 0xFF);
        buf[20] = (byte)((height >> 24) & 0xFF); buf[21] = (byte)((height >> 16) & 0xFF);
        buf[22] = (byte)((height >> 8) & 0xFF); buf[23] = (byte)(height & 0xFF);
        return buf;
    }

    static byte[] BuildWebpVp8Fixture(int width, int height)
    {
        var buf = new byte[32];
        buf[0] = (byte)'R'; buf[1] = (byte)'I'; buf[2] = (byte)'F'; buf[3] = (byte)'F';
        buf[8] = (byte)'W'; buf[9] = (byte)'E'; buf[10] = (byte)'B'; buf[11] = (byte)'P';
        buf[12] = (byte)'V'; buf[13] = (byte)'P'; buf[14] = (byte)'8'; buf[15] = (byte)' ';
        buf[20] = 0x00; // keyframe bit = 0
        buf[23] = 0x9D; buf[24] = 0x01; buf[25] = 0x2A;
        buf[26] = (byte)(width & 0xFF); buf[27] = (byte)((width >> 8) & 0x3F);
        buf[28] = (byte)(height & 0xFF); buf[29] = (byte)((height >> 8) & 0x3F);
        return buf;
    }

    static byte[] BuildWebpVp8lFixture(int width, int height)
    {
        var buf = new byte[28];
        buf[0] = (byte)'R'; buf[1] = (byte)'I'; buf[2] = (byte)'F'; buf[3] = (byte)'F';
        buf[8] = (byte)'W'; buf[9] = (byte)'E'; buf[10] = (byte)'B'; buf[11] = (byte)'P';
        buf[12] = (byte)'V'; buf[13] = (byte)'P'; buf[14] = (byte)'8'; buf[15] = (byte)'L';
        buf[20] = 0x2F;
        uint bits = ((uint)(width - 1) & 0x3FFFu) | (((uint)(height - 1) & 0x3FFFu) << 14);
        WriteUInt32LE(buf, 21, bits);
        return buf;
    }

    static byte[] BuildWebpVp8xFixture(int width, int height)
    {
        var buf = new byte[32];
        buf[0] = (byte)'R'; buf[1] = (byte)'I'; buf[2] = (byte)'F'; buf[3] = (byte)'F';
        buf[8] = (byte)'W'; buf[9] = (byte)'E'; buf[10] = (byte)'B'; buf[11] = (byte)'P';
        buf[12] = (byte)'V'; buf[13] = (byte)'P'; buf[14] = (byte)'8'; buf[15] = (byte)'X';
        int wm1 = width - 1;
        int hm1 = height - 1;
        buf[24] = (byte)(wm1 & 0xFF); buf[25] = (byte)((wm1 >> 8) & 0xFF); buf[26] = (byte)((wm1 >> 16) & 0xFF);
        buf[27] = (byte)(hm1 & 0xFF); buf[28] = (byte)((hm1 >> 8) & 0xFF); buf[29] = (byte)((hm1 >> 16) & 0xFF);
        return buf;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    static byte[] BuildBifFixture(uint version, uint multiplierMs, uint[] timestamps, byte[][] payloads)
    {
        int n = timestamps.Length;
        int headerAndTable = 64 + (n + 1) * 8;
        int payloadTotal = 0;
        for (int i = 0; i < payloads.Length; i++) payloadTotal += payloads[i].Length;

        var data = new byte[headerAndTable + payloadTotal];
        byte[] magic = { 0x89, 0x42, 0x49, 0x46, 0x0D, 0x0A, 0x1A, 0x0A };
        Buffer.BlockCopy(magic, 0, data, 0, magic.Length);
        WriteUInt32LE(data, 8, version);
        WriteUInt32LE(data, 12, (uint)n);
        WriteUInt32LE(data, 16, multiplierMs);

        int cursor = headerAndTable;
        for (int i = 0; i < n; i++)
        {
            int entryPos = 64 + i * 8;
            WriteUInt32LE(data, entryPos, timestamps[i]);
            WriteUInt32LE(data, entryPos + 4, (uint)cursor);
            Buffer.BlockCopy(payloads[i], 0, data, cursor, payloads[i].Length);
            cursor += payloads[i].Length;
        }
        int sentinelPos = 64 + n * 8;
        WriteUInt32LE(data, sentinelPos, 0xFFFFFFFFu);
        WriteUInt32LE(data, sentinelPos + 4, (uint)cursor);
        return data;
    }

    static void WriteUInt32LE(byte[] buf, int offset, uint val)
    {
        buf[offset] = (byte)(val & 0xFFu);
        buf[offset + 1] = (byte)((val >> 8) & 0xFFu);
        buf[offset + 2] = (byte)((val >> 16) & 0xFFu);
        buf[offset + 3] = (byte)((val >> 24) & 0xFFu);
    }

    static byte[] Slice(byte[] src, int offset, int length)
    {
        var dst = new byte[length];
        Buffer.BlockCopy(src, offset, dst, 0, length);
        return dst;
    }
}
