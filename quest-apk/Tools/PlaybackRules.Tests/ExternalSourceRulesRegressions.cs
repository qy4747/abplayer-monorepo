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
}
