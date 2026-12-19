using System.Collections.Generic;
using System.Text;
using ABPlayer;
using Xunit;

public class RemoteMediaRulesRegressions
{
    [Theory]
    [InlineData("http://192.0.2.10:8096", true, "http://192.0.2.10:8096")]
    [InlineData("https://example.com:443/emby/", true, "https://example.com/emby")]
    [InlineData("https://example.com/dav/media//sub/", true, "https://example.com/dav/media/sub")]
    [InlineData("198.51.100.2:5244", true, "http://198.51.100.2:5244")]
    [InlineData("http://user:pass@192.0.2.10:8096", false, "")]
    [InlineData("http://192.0.2.10:8096/emby/../secret", false, "")]
    [InlineData("http://192.0.2.10:8096/emby/%2e%2e/secret", false, "")]
    [InlineData("http://192.0.2.10:8096/emby?a=1", false, "")]
    [InlineData("http://192.0.2.10:8096/emby#frag", false, "")]
    [InlineData("ftp://192.0.2.10/files", false, "")]
    [InlineData("http://192.0.2.10\\dav", false, "")]
    [InlineData("", false, "")]
    public void NormalizeBaseUrlAllowsSafeSubpathsOnly(string raw, bool expectedOk, string expected)
    {
        bool ok = RemoteMediaRules.TryNormalizeBaseUrl(raw, out string got);
        Assert.Equal(expectedOk, ok);
        if (expectedOk) Assert.Equal(expected, got);
    }

    [Fact]
    public void PrefixMatchEnforcesSegmentBoundaryAndActiveTieBreak()
    {
        Assert.True(RemoteMediaRules.MatchesBaseUrlPrefix("https://nas.test/emby", "https://nas.test/emby/Items/1"));
        Assert.True(RemoteMediaRules.MatchesBaseUrlPrefix("https://nas.test/emby", "https://nas.test/emby"));
        Assert.False(RemoteMediaRules.MatchesBaseUrlPrefix("https://nas.test/emby", "https://nas.test/emby2/Items/1"));
        Assert.False(RemoteMediaRules.MatchesBaseUrlPrefix("https://nas.test/emby", "http://nas.test/emby/Items/1"));
        Assert.False(RemoteMediaRules.MatchesBaseUrlPrefix("https://nas.test:443/emby", "https://nas.test:8443/emby/Items/1"));

        var items = new List<(string Id, string Url)>
        {
            ("root", "https://nas.test"),
            ("emby1", "https://nas.test/emby"),
            ("emby2", "https://nas.test/emby"),
            ("alist", "https://nas.test/alist")
        };
        var picked = RemoteMediaRules.SelectBestPrefixMatch(items.ConvertAll(x => new Box(x.Id, x.Url)), x => x.Id, x => x.Url, "emby2", "https://nas.test/emby/Items/9/Images/Primary");
        Assert.NotNull(picked);
        Assert.Equal("emby2", picked.Id);
    }

    sealed class Box
    {
        public string Id, Url;
        public Box(string id, string url) { Id = id; Url = url; }
    }

    [Theory]
    [InlineData("X-Emby-Token", true)]
    [InlineData("x-mediabrowser-token", true)]
    [InlineData("Authorization", true)]
    [InlineData("Cookie", true)]
    [InlineData("X-Access-Token", true)]
    [InlineData("User-Agent", false)]
    [InlineData("Accept", false)]
    public void SensitiveHeadersIncludeEmbyTokens(string header, bool expected)
    {
        Assert.Equal(expected, RemoteMediaRules.IsSensitiveAuthHeader(header));
    }

    [Fact]
    public void AllowedAuthMatrixRejectsInvalidPairs()
    {
        Assert.True(RemoteMediaRules.IsAllowedCloudAuth("webdav", "basic"));
        Assert.True(RemoteMediaRules.IsAllowedCloudAuth("webdav", "none"));
        Assert.False(RemoteMediaRules.IsAllowedCloudAuth("webdav", "pkce"));
        Assert.True(RemoteMediaRules.IsAllowedCloudAuth("openlist", "password"));
        Assert.True(RemoteMediaRules.IsAllowedCloudAuth("openlist", "token"));
        Assert.True(RemoteMediaRules.IsAllowedCloudAuth("openlist", "none"));
        Assert.True(RemoteMediaRules.IsAllowedCloudAuth("115_open", "pkce"));
        Assert.False(RemoteMediaRules.IsAllowedCloudAuth("115_open", "basic"));

        Assert.True(RemoteMediaRules.IsAllowedEmbyAuth("emby", "api_key"));
        Assert.True(RemoteMediaRules.IsAllowedEmbyAuth("jellyfin", "password"));
        Assert.True(RemoteMediaRules.IsAllowedEmbyAuth("emby", "token"));
        Assert.False(RemoteMediaRules.IsAllowedEmbyAuth("plex", "api_key"));
    }

    [Fact]
    public void UpsertPreservesLocalEntriesAndSecretOnlyWhenBindingMatches()
    {
        Assert.True(RemoteMediaRules.ShouldPreserveSecret("115_open", "https://proapi.115.com", "pkce", "115_open", "https://proapi.115.com/", "pkce", ""));
        Assert.False(RemoteMediaRules.ShouldPreserveSecret("webdav", "https://a.test/dav", "basic", "webdav", "https://b.test/dav", "basic", ""));
        Assert.False(RemoteMediaRules.ShouldPreserveSecret("webdav", "https://a.test/dav", "basic", "webdav", "https://a.test/dav", "basic", "newpass"));

        var existing = new List<string> { "local1", "shared" };
        var incoming = new List<string> { "shared", "added" };
        var merged = RemoteMediaRules.UpsertById(existing, incoming, x => x, (oldV, newV) => newV, 16);
        Assert.Equal(new[] { "local1", "shared", "added" }, merged);
    }

    [Fact]
    public void PairingPayloadLimitChecksBothUtf8AndUtf16()
    {
        Assert.True(RemoteMediaRules.FitsPairingPayloadLimit(new string('a', 65536)));
        Assert.False(RemoteMediaRules.FitsPairingPayloadLimit(new string('a', 65537)));
        // Each CJK char is 3 UTF-8 bytes; 22000 * 3 = 66000 > 65536 even though UTF-16 length is 22000.
        string cjk = new string('中', 22000);
        Assert.True(cjk.Length < 65536);
        Assert.True(Encoding.UTF8.GetByteCount(cjk) > 65536);
        Assert.False(RemoteMediaRules.FitsPairingPayloadLimit(cjk));
    }

    [Fact]
    public void WebDavParserSkipsSelfAndRejectsXxe()
    {
        string xml = "<?xml version=\"1.0\"?><D:multistatus xmlns:D=\"DAV:\">" +
                     "<D:response><D:href>/dav/movies/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>" +
                     "<D:response><D:href>/dav/movies/Sci-Fi/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype><D:displayname>Sci-Fi</D:displayname></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>" +
                     "<D:response><D:href>/dav/movies/Test%20Film%20VR180_LR.mp4</D:href><D:propstat><D:prop><D:getcontentlength>1048576</D:getcontentlength></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>" +
                     "<D:response><D:href>/other/escape.mp4</D:href><D:propstat><D:prop><D:getcontentlength>10</D:getcontentlength></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>" +
                     "</D:multistatus>";
        Assert.True(WebDavXmlParser.TryParseMultiStatus(xml, "https://nas.test/dav", "/movies", out var entries, out bool truncated, out string err));
        Assert.False(truncated);
        Assert.Equal("", err);
        Assert.Equal(2, entries.Count);
        Assert.True(entries[0].IsCollection);
        Assert.Equal("/movies/Sci-Fi", entries[0].RelativePath);
        Assert.False(entries[1].IsCollection);
        Assert.Equal("Test Film VR180_LR.mp4", entries[1].Name);
        Assert.Equal(1048576L, entries[1].ContentLength);

        string xxe = "<?xml version=\"1.0\"?><!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><D:multistatus xmlns:D=\"DAV:\"/>";
        Assert.False(WebDavXmlParser.TryParseMultiStatus(xxe, "https://nas.test/dav", "/", out _, out _, out _));
    }

    [Fact]
    public void PkceAndEmbyHelpersFollowContracts()
    {
        CloudDriveRules.GeneratePkcePair(out string verifier, out string challenge);
        Assert.InRange(verifier.Length, 43, 128);
        Assert.Equal(CloudDriveRules.ComputePkceChallenge(verifier), challenge);
        Assert.DoesNotContain("+", challenge);
        Assert.DoesNotContain("/", challenge);
        Assert.DoesNotContain("=", challenge);

        Assert.Equal(1, CloudDriveRules.ComputeBackoffSeconds(0));
        Assert.Equal(4, CloudDriveRules.ComputeBackoffSeconds(2));
        Assert.Equal(45, CloudDriveRules.ComputeBackoffSeconds(1, 45));
        Assert.Equal(60, CloudDriveRules.ComputeBackoffSeconds(1, 120));

        Assert.Equal(1500L, EmbyRules.TicksToMs(15_000_000L));
        Assert.Equal(15_000_000L, EmbyRules.MsToTicks(1500L));

        string auth = EmbyRules.BuildAuthorizationHeader("ABPlayer", "Quest\"3\r\n", "dev-1", "1.2.4", "tok\"x");
        Assert.DoesNotContain("\r", auth);
        Assert.DoesNotContain("\n", auth);
        Assert.Contains("Client=\"ABPlayer\"", auth);
        Assert.Contains("Device=\"Quest3\"", auth);
        Assert.Contains("Token=\"tokx\"", auth);

        Assert.Equal("https://nas.test/emby/videos/1/master.m3u8", EmbyRules.ResolveEmbyPlayUrl("https://nas.test/emby", "/emby/videos/1/master.m3u8"));
        Assert.Equal("https://nas.test/emby/videos/1/master.m3u8", EmbyRules.ResolveEmbyPlayUrl("https://nas.test/emby", "/videos/1/master.m3u8"));
        Assert.Equal("https://cdn.test/v.mp4", EmbyRules.ResolveEmbyPlayUrl("https://nas.test/emby", "https://cdn.test/v.mp4"));

        Assert.True(RemoteMediaRules.TryDetectVrAndStereoFromFilename("Movie.VR180.SBS.mp4", out string proj, out string layout));
        Assert.Equal("VR180", proj);
        Assert.Equal("sbs", layout);

        Assert.True(EmbyRules.MapVideo3DFormat("HalfTopAndBottom", out proj, out layout));
        Assert.Equal("flat", proj);
        Assert.Equal("tb", layout);
    }

    [Fact]
    public void AutoReResolveRespectsCooldownMaxAndReset()
    {
        Assert.True(RemoteMediaRules.CanAutoReResolve(0, 0, 0, out bool reset));
        Assert.False(reset);
        Assert.False(RemoteMediaRules.CanAutoReResolve(1, 30, 30, out _));
        Assert.True(RemoteMediaRules.CanAutoReResolve(1, 61, 61, out _));
        Assert.False(RemoteMediaRules.CanAutoReResolve(3, 120, 120, out _));
        Assert.True(RemoteMediaRules.CanAutoReResolve(3, 10, 600, out reset));
        Assert.True(reset);
    }

    [Fact]
    public void EpisodeLabelsSeasonsAndResumeSanitizationHandleEdgeCases()
    {
        // Specials (Season 0) listed first must not hijack default selection from Season 1.
        Assert.Equal(1, EmbyRules.PickDefaultSeasonIndex(new[] { 0, 1, 2 }));
        Assert.Equal(0, EmbyRules.PickDefaultSeasonIndex(new[] { 0 }));
        Assert.Equal(0, EmbyRules.PickDefaultSeasonIndex(System.Array.Empty<int>()));

        // Normal, merged multi-episode, and unnumbered OVA/specials formatting.
        Assert.Equal("第3集", EmbyRules.FormatEpisodeShortLabel(3, 0, "Title", 1));
        Assert.Equal("第1-2集", EmbyRules.FormatEpisodeShortLabel(1, 2, "Double", 1));
        Assert.Equal("OVA 特别篇", EmbyRules.FormatEpisodeShortLabel(0, 0, "OVA 特别篇", 1));
        Assert.Equal("SP 4", EmbyRules.FormatEpisodeShortLabel(0, 0, "", 4));

        Assert.Equal("第1-2集 序幕", EmbyRules.FormatEpisodePartLabel(1, 1, 2, "序幕", 1));
        Assert.Equal("第5集", EmbyRules.FormatEpisodePartLabel(1, 5, 0, "第5集", 5));
        Assert.Equal("SP 剧场版", EmbyRules.FormatEpisodePartLabel(0, 0, 0, "剧场版", 1));

        Assert.Equal("三体 · S01E03", EmbyRules.FormatEpisodeSubhead("三体", 1, 3, 0));
        Assert.Equal("三体 · S02E01-E02", EmbyRules.FormatEpisodeSubhead("三体", 2, 1, 2));

        // Near-EOF resume resets to 0 so opening an episode never hits instant end-of-stream.
        Assert.Equal(0d, RemoteMediaRules.SanitizeResumeSeconds(119.2, 120));
        Assert.Equal(0d, RemoteMediaRules.SanitizeResumeSeconds(9.2, 10));
        Assert.Equal(45.5, RemoteMediaRules.SanitizeResumeSeconds(45.5, 120));
        Assert.Equal(0d, RemoteMediaRules.SanitizeResumeSeconds(double.NaN, 120));

        Assert.True(RemoteMediaRules.IsImageFilename("poster.JPG"));
        Assert.True(RemoteMediaRules.IsImageFilename("clip.webp"));
        Assert.False(RemoteMediaRules.IsImageFilename("movie.mp4"));
    }
}
