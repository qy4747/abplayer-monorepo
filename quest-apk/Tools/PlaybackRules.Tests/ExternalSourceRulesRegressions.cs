using ABPlayer;
using Xunit;

public class ExternalSourceRulesRegressions
{
    [Fact]
    public void QualityUsesExactProviderIdWhenAvailable()
    {
        var ids = new System.Collections.Generic.Dictionary<string, string>
        {
            ["720p"] = "HD", ["1080p"] = "1080p", ["custom"] = "CuStoM"
        };
        Assert.Equal("", ExternalSourceRules.ProviderQualityId("auto", ids));
        Assert.Equal("1080P", ExternalSourceRules.ProviderQualityId("1080p", null));
        Assert.Equal("4K", ExternalSourceRules.ProviderQualityId("4k", ids));
        Assert.Equal("1080p", ExternalSourceRules.ProviderQualityId("1080p", ids));
        Assert.Equal("HD", ExternalSourceRules.ProviderQualityId("720p", ids));
        Assert.Equal("CuStoM", ExternalSourceRules.ProviderQualityId("custom", ids));
    }

    [Theory]
    [InlineData("1080p", 720, 1280, true)]
    [InlineData("1080p60", 1280, 720, true)]
    [InlineData("1080p", 1080, 1920, false)]
    [InlineData("4k", 0, 0, false)]
    [InlineData("auto", 1280, 720, false)]
    [InlineData("custom", 1280, 720, false)]
    public void CompareSourceResolutionInEitherOrientation(string key, int w, int h, bool below) =>
        Assert.Equal(below, ExternalSourceRules.BelowRequestedQuality(key, w, h));

    [Theory]
    [InlineData("GET", "/api/v1/modes/a/feed", 502, "upstream", "retry", true)]
    [InlineData("GET", "/api/v1/modes/b/feed", 504, "timeout", "retry", true)]
    [InlineData("GET", "/api/v1/modes", 0, null, null, true)]
    [InlineData("GET", "/api/v1/modes", 401, "unauthorized", "none", true)]
    [InlineData("GET", "/api/v1/modes", 401, "need_login", "login", false)]
    [InlineData("GET", "/api/v1/modes", 403, "need_verify", "login", false)]
    [InlineData("GET", "/api/v1/modes", 502, "need_proxy", "proxy", false)]
    [InlineData("GET", "/api/v1/modes", 502, "upstream", "none", false)]
    [InlineData("POST", "/api/v1/play", 502, "upstream", "retry", true)]
    [InlineData("POST", "/api/v1/play", 504, "timeout", "retry", true)]
    [InlineData("POST", "/api/v1/play", 0, null, null, false)]
    [InlineData("POST", "/api/v1/play", 404, "not_found", "none", false)]
    [InlineData("POST", "/api/v1/auth/a/logout", 502, "upstream", "retry", false)]
    [InlineData("POST", "/api/v1/auth/a/qr", 0, null, null, false)]
    public void LocalRetryRequiresASafeRequestOrExplicitRejection(string method, string path,
        long status, string code, string action, bool retry)
    {
        Assert.Equal(retry, ExternalSourceRules.CanRetryLocalRequest(method, path, status, code, action));
    }

    [Theory]
    [InlineData(false, true, 1, 1, false)]
    [InlineData(false, true, 1, 2, true)]
    [InlineData(true, true, 2, 2, true)]
    [InlineData(false, false, 0, 2, false)]
    [InlineData(true, false, 0, 2, true)]
    public void SupersededPlayAndEndpointGuardBlocksStaleRetries(bool endpointChanged, bool isPlayRequest,
        int requestSeq, int latestPlaySeq, bool expectedSuperseded)
    {
        Assert.Equal(expectedSuperseded, ExternalSourceRules.IsRequestSuperseded(
            endpointChanged, isPlayRequest, requestSeq, latestPlaySeq));
    }

    [Theory]
    [InlineData(true, true, false, false, 0, true)]   // POST /api/v1/play disconnect -> mark stale for next manual retry
    [InlineData(true, true, false, true, 0, false)]   // GET disconnect on attempt 0 -> immediate auto-rebind handles it
    [InlineData(true, true, false, true, 1, true)]    // GET disconnect persisted on attempt 1 -> mark stale
    [InlineData(true, false, true, true, 0, false)]   // 401 unauthorized on attempt 0 -> immediate auto-rebind handles it
    [InlineData(true, false, true, true, 1, true)]    // 401 unauthorized persisted on attempt 1 -> mark stale
    [InlineData(true, false, true, false, 0, false)]  // 401 need_login -> upstream auth error, keep local binding
    [InlineData(true, false, false, true, 0, false)]  // 502 upstream retry -> plugin HTTP is reachable
    [InlineData(true, false, false, true, 1, false)]  // 502 upstream on attempt 1 -> plugin HTTP is reachable
    [InlineData(false, true, false, false, 0, false)] // Remote HTTP disconnect -> no local binding to invalidate
    public void DisconnectedLocalBindingInvalidatesWhenNotAutoRetried(bool local, bool connectionError,
        bool authError, bool retryLocal, int attempt, bool expectedInvalidate)
    {
        Assert.Equal(expectedInvalidate, ExternalSourceRules.ShouldInvalidateLocalBinding(
            local, connectionError, authError, retryLocal, attempt));
    }

    [Fact]
    public void AuthorFeedSupportAndHeroDetectionFollowTvCoreContract()
    {
        Assert.True(ExternalSourceRules.SupportsAuthorFeed("short_video", null));
        Assert.True(ExternalSourceRules.SupportsAuthorFeed("video_community", null));
        Assert.True(ExternalSourceRules.SupportsAuthorFeed("vod_drama", new[] { "author" }));
        Assert.True(ExternalSourceRules.SupportsAuthorFeed("", new[] { "creator" }));
        Assert.False(ExternalSourceRules.SupportsAuthorFeed("short_drama", null));
        Assert.False(ExternalSourceRules.SupportsAuthorFeed("live_hub", null));
        Assert.False(ExternalSourceRules.SupportsAuthorFeed("vod_drama", new[] { "home" }));
        Assert.False(ExternalSourceRules.SupportsAuthorFeed("", null));

        Assert.Equal("author:sec123", ExternalSourceRules.AuthorChannelForId("sec123"));
        Assert.Equal("author:sec123", ExternalSourceRules.AuthorChannelForId("author:sec123"));
        Assert.Equal("", ExternalSourceRules.AuthorChannelForId("  "));
        Assert.True(ExternalSourceRules.IsAuthorChannel("author:sec123"));
        Assert.False(ExternalSourceRules.IsAuthorChannel("author:"));
        Assert.False(ExternalSourceRules.IsAuthorChannel("mine"));

        Assert.Equal("author:sec123", ExternalSourceRules.TryParseAuthorCardChannel("user:sec123", "sec123"));
        Assert.Equal("author:sec123", ExternalSourceRules.TryParseAuthorCardChannel("author:sec123", "sec123"));
        Assert.Null(ExternalSourceRules.TryParseAuthorCardChannel("7482001", "sec123"));
        Assert.Null(ExternalSourceRules.TryParseAuthorCardChannel("user:other", "sec123"));

        Assert.True(ExternalSourceRules.IsAuthorHeroCard("user:sec123", "sec123", "author:sec123"));
        Assert.True(ExternalSourceRules.IsAuthorHeroCard("author:sec123", "sec123", "author:sec123"));
        Assert.True(ExternalSourceRules.IsAuthorHeroCard("user:sec123", "", "author:sec123"));
        Assert.False(ExternalSourceRules.IsAuthorHeroCard("7482001", "sec123", "author:sec123"));
        Assert.False(ExternalSourceRules.IsAuthorHeroCard("user:sec123", "sec123", "mine"));

        Assert.Equal("创作者A  ·  12.3万粉丝 · 45作品", ExternalSourceRules.FormatAuthorHeader("创作者A", "12.3万粉丝 · 45作品"));
        Assert.Equal("创作者A", ExternalSourceRules.FormatAuthorHeader("创作者A", ""));
        Assert.Equal("作者主页", ExternalSourceRules.FormatAuthorHeader("", ""));
    }

    [Theory]
    [InlineData("http://192.0.2.10:8080", true, "http://192.0.2.10:8080")]
    [InlineData("https://example.com/", true, "https://example.com")]
    [InlineData("198.51.100.2:9000", true, "http://198.51.100.2:9000")]
    [InlineData("http://user:pass@198.51.100.2:9000", false, "")]
    [InlineData("http://198.51.100.2:9000/api", false, "")]
    [InlineData("http://198.51.100.2:9000?a=1", false, "")]
    [InlineData("ftp://198.51.100.2:21", false, "")]
    [InlineData("", false, "")]
    public void NormalizeOriginMatchesContract(string raw, bool expectedOk, string expectedOrigin)
    {
        bool ok = ExternalSourceRules.TryNormalizeOrigin(raw, out string got);
        Assert.Equal(expectedOk, ok);
        if (expectedOk) Assert.Equal(expectedOrigin, got);
    }

    [Fact]
    public void LoopbackAndSameOriginChecksEnforceStrictBoundary()
    {
        Assert.True(ExternalSourceRules.IsLoopbackOrigin("http://127.0.0.1:41234"));
        Assert.True(ExternalSourceRules.IsLoopbackOrigin("http://localhost:8080"));
        Assert.True(ExternalSourceRules.IsLoopbackOrigin("http://[::1]:8080"));
        Assert.False(ExternalSourceRules.IsLoopbackOrigin("http://192.0.2.2:8080"));
        Assert.False(ExternalSourceRules.IsLoopbackOrigin("http://example.com:8080"));

        const string origin = "http://192.0.2.10:8080";
        Assert.True(ExternalSourceRules.IsSameOrigin(origin, "http://192.0.2.10:8080/media/1.mp4"));
        Assert.False(ExternalSourceRules.IsSameOrigin(origin, "http://192.0.2.10:8081/media/1.mp4"));
        Assert.False(ExternalSourceRules.IsSameOrigin(origin, "https://192.0.2.10:8080/media/1.mp4"));
        Assert.False(ExternalSourceRules.IsSameOrigin(origin, "http://cdn.example.com/1.mp4"));
        Assert.False(ExternalSourceRules.IsSameOrigin(origin, "http://user@192.0.2.10:8080/1.mp4"));
    }

    [Fact]
    public void ResolveUrlHandlesRelativeAndAbsoluteUrls()
    {
        const string origin = "http://192.0.2.10:8080";
        Assert.Equal("http://192.0.2.10:8080/media/abc.mp4?sig=1", ExternalSourceRules.ResolveUrl(origin, "/media/abc.mp4?sig=1"));
        Assert.Equal("http://192.0.2.10:8080/api/v1/image?url=x", ExternalSourceRules.ResolveUrl(origin, "/api/v1/image?url=x"));
        Assert.Equal("https://cdn.example.com/a.jpg", ExternalSourceRules.ResolveUrl(origin, "https://cdn.example.com/a.jpg"));
        Assert.Equal("http://cdn.example.com/a.jpg", ExternalSourceRules.ResolveUrl(origin, "//cdn.example.com/a.jpg"));
        Assert.Equal("", ExternalSourceRules.ResolveUrl(origin, "javascript:alert(1)"));
    }

    [Fact]
    public void MediaOriginRoutingAndAuthEnforceLoopbackBoundary()
    {
        const string api = "http://127.0.0.1:43210";
        const string media = "http://127.0.0.1:43211";
        Assert.Equal("http://127.0.0.1:43211/s/abc/stream.m3u8", ExternalSourceRules.ResolveMediaUrl(api, media, "/s/abc/stream.m3u8"));
        Assert.Equal("http://127.0.0.1:43210/api/v1/downloads/1/file", ExternalSourceRules.ResolveMediaUrl(api, media, "/api/v1/downloads/1/file"));
        Assert.Equal("http://127.0.0.1:43211/s/abs/1.mp4", ExternalSourceRules.ResolveMediaUrl(api, media, "http://127.0.0.1:43211/s/abs/1.mp4"));
        Assert.Equal("http://192.0.2.10:8080/media/1.mp4", ExternalSourceRules.ResolveMediaUrl("http://192.0.2.10:8080", "", "/media/1.mp4"));

        Assert.True(ExternalSourceRules.HasAllowedAuthOrigin(api, media, "bearer", "http://127.0.0.1:43210/api/v1/modes"));
        Assert.True(ExternalSourceRules.HasAllowedAuthOrigin(api, media, "bearer", "http://127.0.0.1:43211/s/abc/stream.m3u8"));
        Assert.False(ExternalSourceRules.HasAllowedAuthOrigin(api, media, "password", "http://127.0.0.1:43211/s/abc/stream.m3u8"));
        Assert.False(ExternalSourceRules.HasAllowedAuthOrigin(api, "http://192.0.2.99:43211", "bearer", "http://192.0.2.99:43211/s/abc/stream.m3u8"));
        Assert.False(ExternalSourceRules.HasAllowedAuthOrigin(api, media, "bearer", "https://cdn.example.com/1.mp4"));
    }

    [Fact]
    public void CookieParsingHandlesSingleAndMergedHeaders()
    {
        Assert.Equal("gw_session=abc123", ExternalSourceRules.TryParseCookieHeader(
            "gw_session=abc123; Path=/; HttpOnly; SameSite=Lax"));
        Assert.Equal("other=1; gw_session=xyz789", ExternalSourceRules.TryParseCookieHeader(
            "other=1; Expires=Wed, 21 Oct 2026 07:28:00 GMT, gw_session=xyz789; Path=/"));
        Assert.Equal("gw_session=new", ExternalSourceRules.TryParseCookieHeader(
            "old=1; Max-Age=0, gw_session=a; Path=/, gw_session=new; HttpOnly"));
        Assert.Equal("abc123", ExternalSourceRules.TryParseCookieValue(
            "gw_session=abc123; Path=/; HttpOnly; SameSite=Lax", "gw_session"));
        Assert.Equal("", ExternalSourceRules.TryParseCookieValue(
            "fake_gw_session=nope; Path=/", "gw_session"));
        Assert.Equal("", ExternalSourceRules.TryParseCookieHeader(""));
    }

    [Fact]
    public void ItemUriRoundTripsWithEscaping()
    {
        string uri = ExternalSourceRules.BuildItemUri("mode-a", "id/with space", "route#1", 12);
        Assert.StartsWith("ext:", uri);
        Assert.True(ExternalSourceRules.TryParseItemUri(uri, out var m, out var id, out var r, out int ep));
        Assert.Equal("mode-a", m);
        Assert.Equal("id/with space", id);
        Assert.Equal("route#1", r);
        Assert.Equal(12, ep);

        string simple = ExternalSourceRules.BuildItemUri("short", "741234");
        Assert.True(ExternalSourceRules.TryParseItemUri(simple, out m, out id, out r, out ep));
        Assert.Equal("short", m);
        Assert.Equal("741234", id);
        Assert.Equal("", r);
        Assert.Equal(-1, ep);
    }

    [Theory]
    [InlineData(83, 61, 0)]
    [InlineData(61, 61, 0)]
    [InlineData(60, 61, 0)]
    [InlineData(83, 96, 83)]
    [InlineData(12, 0, 12)]
    [InlineData(1, 2, 1)]
    [InlineData(double.NaN, 90, 0)]
    public void EpisodeResumeRejectsFinishedOrInvalidPositions(double seconds, double duration, double expected)
    {
        Assert.Equal(expected, ExternalSourceRules.EpisodeResumeSeconds(seconds, duration));
    }

    [Fact]
    public void VideoModeAndProtocolHelpersWork()
    {
        Assert.True(ExternalSourceRules.IsSupportedProtocolVersion("tvcore-1"));
        Assert.True(ExternalSourceRules.IsSupportedProtocolVersion(""));
        Assert.False(ExternalSourceRules.IsSupportedProtocolVersion("other-2"));
        Assert.False(ExternalSourceRules.IsVideoMode("read_listen", new[] { "home" }));
        Assert.False(ExternalSourceRules.IsVideoMode("", new[] { "reader" }));
        Assert.True(ExternalSourceRules.IsVideoMode("short_video", new[] { "home", "search" }));
        Assert.True(ExternalSourceRules.IsPortraitAspect("3:4", false));
        Assert.True(ExternalSourceRules.IsPortraitAspect("16:9", true));
        Assert.False(ExternalSourceRules.IsPortraitAspect("16:9", false));

        Assert.False(ExternalSourceRules.SupportsAuthMode(false, null, true, "m1"));
        Assert.False(ExternalSourceRules.SupportsAuthMode(true, null, false, "m1"));
        Assert.False(ExternalSourceRules.SupportsAuthMode(true, null, true, ""));
        Assert.True(ExternalSourceRules.SupportsAuthMode(true, null, true, "m1"));
        Assert.True(ExternalSourceRules.SupportsAuthMode(true, new[] { "alpha", "beta" }, false, "BETA"));
        Assert.False(ExternalSourceRules.SupportsAuthMode(true, new[] { "alpha", "beta" }, true, "gamma"));
        Assert.False(ExternalSourceRules.ShouldShowModeAuth(false, false, false, false, false));
        Assert.True(ExternalSourceRules.ShouldShowModeAuth(false, false, false, false, true));
        Assert.True(ExternalSourceRules.ShouldShowModeAuth(false, false, true, false, false));
        Assert.True(ExternalSourceRules.ShouldShowModeAuth(true, false, false, false, false));
    }

    [Theory]
    [InlineData("9:16", false, .5625f)]
    [InlineData("1920:1080", true, 1.777778f)]
    [InlineData("1:1000000", true, .5625f)]
    [InlineData(null, true, .5625f)]
    [InlineData("9:0", false, 0)]
    [InlineData("bad", false, 0)]
    public void CoverGeometryUsesBoundedProviderAspect(string aspect, bool portrait, float expected)
        => Assert.Equal(expected, ExternalSourceRules.CoverAspect(aspect, portrait), 5);

    [Theory]
    [InlineData("likes", "likes")]
    [InlineData("collect", "collect")]
    [InlineData("x&y=+%", "x%2526y%253D%252B%2525")]
    public void PersonalTabsRemainScopedOnCursorPages(string tab, string encoded)
    {
        var filters = new System.Collections.Generic.Dictionary<string,string> { ["tab"] = tab };
        string expected = "/api/v1/modes/clips/feed?channel=mine&filter=tab%3D" + encoded;
        Assert.Equal(expected, ExternalSourceRules.FeedPath("clips", "mine", "", filters));
        Assert.Equal(expected + "&cursor=mine%3A2%23x", ExternalSourceRules.FeedPath("clips", "mine", "mine:2#x", filters));
        filters["tab"] = "";
        Assert.Equal("/api/v1/modes/clips/feed?channel=mine", ExternalSourceRules.FeedPath("clips", "mine", "", filters));
        Assert.Equal("/api/v1/modes/a%2Fb/feed", ExternalSourceRules.FeedPath("a/b", "", "", null));
        filters["tab"] = "posts";
        filters["sort"] = "1";
        Assert.Equal("/api/v1/modes/clips/feed?channel=mine&filter=tab%3Dposts%26sort%3D1",
            ExternalSourceRules.FeedPath("clips", "mine", null, filters));
    }

    [Theory]
    [InlineData(true, "p2", "p2")]
    [InlineData(null, "p2", "p2")]
    [InlineData(null, "  p2  ", "p2")]
    [InlineData(false, "p2", "")]
    [InlineData(true, "", "")]
    [InlineData(true, "   ", "")]
    [InlineData(null, null, "")]
    public void ResolveNextCursorHandlesOmittedAndExplicitHasMore(bool? hasMore, string rawCursor, string expected) =>
        Assert.Equal(expected, ExternalSourceRules.ResolveNextCursor(hasMore, rawCursor));
    [Fact]
    public void ResolveSearchNextCursorRespectsRequestedModeBoundary()
    {
        var sections = new (string modeId, bool? hasMore, string nextCursor)[]
        {
            ("A", false, "A2"),
            ("B", true, "B2")
        };
        // Requested mode A explicitly stopped: never borrow mode B or root cursor.
        Assert.Equal("", ExternalSourceRules.ResolveSearchNextCursor("A", sections, true, "root"));
        // Mode B still has more when requesting B.
        Assert.Equal("B2", ExternalSourceRules.ResolveSearchNextCursor("B", sections, true, "root"));
        // Unscoped search can pick the next available section cursor.
        Assert.Equal("B2", ExternalSourceRules.ResolveSearchNextCursor("", sections, true, "root"));
        // Mode C absent from sections may fall back to top-level cursor when root allows it.
        Assert.Equal("root", ExternalSourceRules.ResolveSearchNextCursor("C", sections, true, "root"));
        Assert.Equal("", ExternalSourceRules.ResolveSearchNextCursor("C", sections, false, "root"));
    }

    [Fact]
    public void LargeIntegerTokenHelpersHandleValuesBeyondInt64WithoutThrowing()
    {
        var uint64High = System.Numerics.BigInteger.Parse("9223372036854775808"); // 2^63
        var huge60Digits = System.Numerics.BigInteger.Parse("123456789012345678901234567890123456789012345678901234567890");
        var negBeyondInt64 = System.Numerics.BigInteger.Parse("-9223372036854775809");

        Assert.Equal("9223372036854775808", ExternalSourceRules.FormatIntegerTokenValue(uint64High));
        Assert.Equal("123456789012345678901234567890123456789012345678901234567890",
            ExternalSourceRules.FormatIntegerTokenValue(huge60Digits));
        Assert.Equal("-9223372036854775809", ExternalSourceRules.FormatIntegerTokenValue(negBeyondInt64));
        Assert.Equal("42", ExternalSourceRules.FormatIntegerTokenValue(42L));
        Assert.Equal("0", ExternalSourceRules.FormatIntegerTokenValue(System.Numerics.BigInteger.Zero));

        Assert.True(ExternalSourceRules.TryParseIntegerBool("9223372036854775808"));
        Assert.True(ExternalSourceRules.TryParseIntegerBool("-9223372036854775809"));
        Assert.False(ExternalSourceRules.TryParseIntegerBool("0"));
        Assert.False(ExternalSourceRules.TryParseIntegerBool("-0"));
        Assert.Null(ExternalSourceRules.TryParseIntegerBool(""));
        Assert.Null(ExternalSourceRules.TryParseIntegerBool("12.3"));

        Assert.Equal(0, ExternalSourceRules.TryParseBoundedInt("9223372036854775808"));
        Assert.Equal(7, ExternalSourceRules.TryParseBoundedInt("9223372036854775808", 7));
        Assert.Equal(0, ExternalSourceRules.TryParseBoundedInt("3000000000"));
        Assert.Equal(123, ExternalSourceRules.TryParseBoundedInt(" 123 "));
        Assert.Equal(-4, ExternalSourceRules.TryParseBoundedInt("-4"));
    }

    [Fact]
    public void SubSourceOrderAndActiveResolutionPreserveSavedOrderAndHandleAdditionsOrRemovals()
    {
        var ordered = ExternalSourceRules.ApplySavedOrder(
            new[] { "douyin", "iyingshi", "iduanju", "newsite" },
            new[] { "iduanju", "removed", "douyin", "iduanju" });
        Assert.Equal(new[] { "iduanju", "douyin", "iyingshi", "newsite" }, ordered);

        var movedTop = ExternalSourceRules.ReorderId(ordered, "newsite", 0);
        Assert.Equal(new[] { "newsite", "iduanju", "douyin", "iyingshi" }, movedTop);

        var movedDown = ExternalSourceRules.ReorderId(movedTop, "newsite", 1);
        Assert.Equal(new[] { "iduanju", "newsite", "douyin", "iyingshi" }, movedDown);

        // Current mode wins while valid; empty current restores saved mode; missing saved falls back to first ordered.
        Assert.Equal("douyin", ExternalSourceRules.ResolveActiveModeId(ordered, "douyin", "iyingshi"));
        Assert.Equal("iyingshi", ExternalSourceRules.ResolveActiveModeId(ordered, "", "iyingshi"));
        Assert.Equal("iduanju", ExternalSourceRules.ResolveActiveModeId(ordered, "", "removed"));
        Assert.Equal("iyingshi", ExternalSourceRules.ResolveActiveModeId(ordered, "removed", "iyingshi"));
        Assert.Equal("", ExternalSourceRules.ResolveActiveModeId(System.Array.Empty<string>(), "douyin", "iyingshi"));
    }
}
