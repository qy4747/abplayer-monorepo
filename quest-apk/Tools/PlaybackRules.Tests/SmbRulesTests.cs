using System;
using System.Collections.Generic;
using ABPlayer;
using Xunit;

namespace PlaybackRules.Tests;

public sealed class SmbRulesTests
{
    [Theory]
    [InlineData("192.0.2.76", "192.0.2.76", 445, "", "")]
    [InlineData("192.0.2.76:1445", "192.0.2.76", 1445, "", "")]
    [InlineData("nas1", "nas1", 445, "", "")]
    [InlineData("nas1.local:445", "nas1.local", 445, "", "")]
    [InlineData("smb://192.0.2.76/video", "192.0.2.76", 445, "video", "")]
    [InlineData("smb://192.0.2.76:4450/Media/VR%20180/demo.mp4", "192.0.2.76", 4450, "Media", "VR 180/demo.mp4")]
    [InlineData(@"\\192.0.2.76\video\movies\film.mkv", "192.0.2.76", 445, "video", "movies/film.mkv")]
    [InlineData("[fd00::1]:445", "fd00::1", 445, "", "")]
    [InlineData("smb://[fe80::1]:1445/share/clip.mp4", "fe80::1", 1445, "share", "clip.mp4")]
    public void ParseSmbInputNormalizesValidForms(
        string raw, string expectedHost, int expectedPort, string expectedShare, string expectedPath)
    {
        Assert.True(SmbRules.TryParseSmbInput(raw, out string host, out int port, out string share, out string rel, out string err), err);
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
        Assert.Equal(expectedShare, share);
        Assert.Equal(expectedPath, rel);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("smb://user:secret@192.0.2.76/video")]
    [InlineData("smb://admin@nas1/video")]
    [InlineData("http://192.0.2.76/video")]
    [InlineData("file:///etc/passwd")]
    [InlineData("smb://192.0.2.76/video?token=abc")]
    [InlineData("smb://192.0.2.76/video#frag")]
    [InlineData("smb://192.0.2.76:0/video")]
    [InlineData("smb://192.0.2.76:70000/video")]
    [InlineData("127.1")]
    [InlineData("bad..host")]
    [InlineData("smb://192.0.2.76/video/../secret")]
    [InlineData("smb://192.0.2.76/video/%2e%2e/secret")]
    [InlineData("smb://192.0.2.76/video/%252e%252e/secret")]
    [InlineData("smb://192.0.2.76/video/file%2f..%2fetc")]
    [InlineData(@"\\192.0.2.76\video\..\etc\passwd")]
    [InlineData("smb://192.0.2.76/video/movie.mp4:ads")]
    [InlineData("smb://192.0.2.76/video/bad\0name.mp4")]
    [InlineData("smb://192.0.2.76/video/bad\nline.mp4")]
    public void ParseSmbInputRejectsCredentialsUnsafeSchemesAndTraversal(string badInput)
    {
        Assert.False(SmbRules.TryParseSmbInput(badInput, out _, out _, out _, out _, out string err));
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void MediaUriRoundTripsWithoutCredentialsAndRejectsTraversal()
    {
        string uri = SmbRules.BuildMediaUri("192.0.2.76", 445, "Video Share", "4K Movies/测试 电影.mkv");
        Assert.Equal("smb://192.0.2.76/Video%20Share/4K%20Movies/%E6%B5%8B%E8%AF%95%20%E7%94%B5%E5%BD%B1.mkv", uri);
        Assert.DoesNotContain("@", uri);

        Assert.True(SmbRules.TryParseMediaUri(uri, out string host, out int port, out string share, out string rel));
        Assert.Equal("192.0.2.76", host);
        Assert.Equal(445, port);
        Assert.Equal("Video Share", share);
        Assert.Equal("4K Movies/测试 电影.mkv", rel);

        string ipv6Uri = SmbRules.BuildMediaUri("fd00::76", 1445, "media", "sub/a.mp4");
        Assert.Equal("smb://[fd00::76]:1445/media/sub/a.mp4", ipv6Uri);
        Assert.True(SmbRules.TryParseMediaUri(ipv6Uri, out host, out port, out share, out rel));
        Assert.Equal("fd00::76", host);
        Assert.Equal(1445, port);

        Assert.Equal("", SmbRules.BuildMediaUri("192.0.2.76", 445, "video", "../escape.mp4"));
        Assert.False(SmbRules.TryParseMediaUri("smb://192.0.2.76", out _, out _, out _, out _));
        Assert.False(SmbRules.TryParseMediaUri("smb://user:pass@192.0.2.76/video/a.mp4", out _, out _, out _, out _));

        // Literal '%' in valid filenames round-trips without breaking traversal checks.
        string pctUri = SmbRules.BuildMediaUri("192.0.2.76", 445, "video", "100%_demo/50%.mp4");
        Assert.Equal("smb://192.0.2.76/video/100%25_demo/50%25.mp4", pctUri);
        Assert.True(SmbRules.TryParseMediaUri(pctUri, out host, out port, out share, out rel));
        Assert.Equal("100%_demo/50%.mp4", rel);

        // IPv6 non-default port formatting round-trips cleanly for editor prefill.
        string ipv6Edit = SmbRules.FormatHostForAddress("fd00::1", 1445);
        Assert.Equal("[fd00::1]:1445", ipv6Edit);
        Assert.True(SmbRules.TryParseSmbInput(ipv6Edit, out host, out port, out _, out _, out _));
        Assert.Equal("fd00::1", host);
        Assert.Equal(1445, port);
        Assert.Equal("[fd00::1]", SmbRules.FormatHostForAddress("fd00::1", 445));
    }

    [Fact]
    public void CatalogItemUriRoundTripsAndRejectsTraversal()
    {
        string uri = SmbRules.BuildCatalogItemUri("srv-1", "video", "anime/ep 01.mkv");
        Assert.StartsWith("smb:", uri);
        Assert.True(SmbRules.TryParseCatalogItemUri(uri, out string sid, out string share, out string rel));
        Assert.Equal("srv-1", sid);
        Assert.Equal("video", share);
        Assert.Equal("anime/ep 01.mkv", rel);

        Assert.False(SmbRules.TryParseCatalogItemUri("smb://192.0.2.76/video/a.mp4", out _, out _, out _));
        Assert.False(SmbRules.TryParseCatalogItemUri("smb:srv-1:video:..%2Fsecret", out _, out _, out _));
        Assert.False(SmbRules.TryParseCatalogItemUri("smb:srv-1:..:file.mp4", out _, out _, out _));
    }

    [Fact]
    public void RelativePathHelpersEnforceTraversalDepthAndJoinBoundaries()
    {
        Assert.True(SmbRules.TryNormalizeRelativePath("", out string root));
        Assert.Equal("", root);
        Assert.True(SmbRules.TryNormalizeRelativePath("/a//b\\c/", out string norm));
        Assert.Equal("a/b/c", norm);
        Assert.True(SmbRules.TryJoinRelativePath("a/b", "clip.mp4", out string joined));
        Assert.Equal("a/b/clip.mp4", joined);
        Assert.True(SmbRules.TryGetParentRelativePath("a/b/clip.mp4", out string parent));
        Assert.Equal("a/b", parent);
        Assert.True(SmbRules.TryGetParentRelativePath("top", out parent));
        Assert.Equal("", parent);
        Assert.False(SmbRules.TryGetParentRelativePath("", out _));

        // Traversal & encoded traversal & ADS & excessive depth
        Assert.False(SmbRules.TryJoinRelativePath("a/b", "..", out _));
        Assert.False(SmbRules.TryJoinRelativePath("a/b", "sub/file", out _));
        Assert.False(SmbRules.TryNormalizeRelativePath("a/%2e%2e/b", out _));
        Assert.False(SmbRules.TryNormalizeRelativePath("a/%252e%252e/b", out _));
        Assert.False(SmbRules.TryNormalizeRelativePath("a/file.mp4:Zone.Identifier", out _));

        var deep = string.Join("/", System.Linq.Enumerable.Repeat("d", SmbRules.MaxPathDepth + 1));
        Assert.False(SmbRules.TryNormalizeRelativePath(deep, out _));
    }

    [Fact]
    public void CredentialValidationAndSecretPreservationBoundaries()
    {
        Assert.True(SmbRules.ValidateCredentials("guest", "", "", "", out _));
        Assert.True(SmbRules.ValidateCredentials("password", "WORKGROUP", "nasuser", "p@ss!", out _));
        Assert.False(SmbRules.ValidateCredentials("password", "", "", "secret", out _));
        Assert.False(SmbRules.ValidateCredentials("kerberos", "", "u", "p", out _));
        Assert.False(SmbRules.ValidateCredentials("password", "", "bad\nuser", "pass", out _));
        Assert.False(SmbRules.ValidateCredentials("password", "", "user", "bad\0pass", out _));

        // Preserves password ONLY when host, port, authMode, domain, and username are all unchanged.
        Assert.True(SmbRules.ShouldPreserveSecret(
            "192.0.2.76", 445, "password", "WORKGROUP", "alice",
            "192.0.2.76", 445, "password", "workgroup", "alice", ""));
        // Changing host/port/username MUST NOT carry old password across!
        Assert.False(SmbRules.ShouldPreserveSecret(
            "192.0.2.76", 445, "password", "", "alice",
            "192.0.2.99", 445, "password", "", "alice", ""));
        Assert.False(SmbRules.ShouldPreserveSecret(
            "192.0.2.76", 445, "password", "", "alice",
            "192.0.2.76", 1445, "password", "", "alice", ""));
        Assert.False(SmbRules.ShouldPreserveSecret(
            "192.0.2.76", 445, "password", "", "alice",
            "192.0.2.76", 445, "password", "", "bob", ""));
        Assert.False(SmbRules.ShouldPreserveSecret(
            "192.0.2.76", 445, "password", "", "alice",
            "192.0.2.76", 445, "guest", "", "", ""));
        Assert.False(SmbRules.ShouldPreserveSecret(
            "192.0.2.76", 445, "password", "", "alice",
            "192.0.2.76", 445, "password", "", "alice", "newpass"));
    }

    [Fact]
    public void RedactSensitiveStripsPasswordsUserinfoAndKeyValues()
    {
        // Pattern-only redaction (NO explicit secret arguments passed!) must strip userinfo and key-value secrets.
        string raw = "Connect smb://alice:MyS3cr3t!@192.0.2.76/video failed; password=\"MyS3cr3t!\", ntlm=deadbeef, sessionKey:abc123";
        string patternOnly = SmbRules.RedactSensitive(raw);
        Assert.DoesNotContain("MyS3cr3t!", patternOnly);
        Assert.DoesNotContain("alice:", patternOnly);
        Assert.DoesNotContain("deadbeef", patternOnly);
        Assert.DoesNotContain("abc123", patternOnly);
        Assert.Contains("smb://***@192.0.2.76/video", patternOnly);

        // Explicit secret redaction also strips arbitrary tokens outside key=value context.
        string freeText = SmbRules.RedactSensitive("Auth failed near UltraSecretToken99 on nas1", "UltraSecretToken99");
        Assert.DoesNotContain("UltraSecretToken99", freeText);
        Assert.Contains("nas1", freeText);
    }

    [Fact]
    public void ReconnectBackoffAndRetryableStatusClassification()
    {
        Assert.Equal(250, SmbRules.ComputeReconnectDelayMs(0));
        Assert.Equal(500, SmbRules.ComputeReconnectDelayMs(1));
        Assert.Equal(1000, SmbRules.ComputeReconnectDelayMs(2));
        Assert.Equal(-1, SmbRules.ComputeReconnectDelayMs(SmbRules.MaxReconnectAttempts));
        Assert.Equal(-1, SmbRules.ComputeReconnectDelayMs(-1));

        // Retryable session/transport drops
        Assert.True(SmbRules.IsRetryableStatus(SmbRules.StatusUserSessionDeleted, false));
        Assert.True(SmbRules.IsRetryableStatus(SmbRules.StatusNetworkNameDeleted, false));
        Assert.True(SmbRules.IsRetryableStatus(SmbRules.StatusFileClosed, false));
        Assert.True(SmbRules.IsRetryableStatus(SmbRules.StatusConnectionReset, false));
        Assert.True(SmbRules.IsRetryableStatus(0u, isIoDisconnect: true));

        // Permanent auth / permission / missing-file errors must NOT loop reconnect
        Assert.False(SmbRules.IsRetryableStatus(SmbRules.StatusLogonFailure, true));
        Assert.False(SmbRules.IsRetryableStatus(SmbRules.StatusAccessDenied, true));
        Assert.False(SmbRules.IsRetryableStatus(SmbRules.StatusObjectNameNotFound, true));
        Assert.False(SmbRules.IsRetryableStatus(SmbRules.StatusBadNetworkName, true));
        Assert.False(SmbRules.IsRetryableStatus(SmbRules.StatusAccountLockedOut, true));
    }

    [Fact]
    public void HiddenEntriesSidecarsLanHostSortingAndPaging()
    {
        Assert.True(SmbRules.IsHiddenOrAdminShare("IPC$"));
        Assert.True(SmbRules.IsHiddenOrAdminShare("ADMIN$"));
        Assert.False(SmbRules.IsHiddenOrAdminShare("video"));

        Assert.True(SmbRules.IsHiddenSystemEntry("@eaDir"));
        Assert.True(SmbRules.IsHiddenSystemEntry("#recycle"));
        Assert.True(SmbRules.IsHiddenSystemEntry("._movie.mp4"));
        Assert.False(SmbRules.IsHiddenSystemEntry("movie.mp4"));

        Assert.True(SmbRules.IsSidecarPosterForVideo("Demo.2026.mkv", "Demo.2026.jpg"));
        Assert.True(SmbRules.IsSidecarPosterForVideo("Demo.2026.mkv", "Demo.2026-poster.png"));
        Assert.False(SmbRules.IsSidecarPosterForVideo("Demo.2026.mkv", "Other.jpg"));

        Assert.True(SmbRules.IsSidecarSubtitleForVideo("Demo.mkv", "Demo.srt"));
        Assert.True(SmbRules.IsSidecarSubtitleForVideo("Demo.mkv", "Demo.zh-Hans.ass"));
        Assert.False(SmbRules.IsSidecarSubtitleForVideo("Demo.mkv", "Demo2.srt"));
        // Binary bitmap subtitle containers (.sup PGS / .sub VobSub) and generic .xml metadata/danmaku files must NOT auto-mount as sidecars.
        Assert.False(SmbRules.IsSidecarSubtitleForVideo("Demo.mkv", "Demo.sup"));
        Assert.False(SmbRules.IsSidecarSubtitleForVideo("Demo.mkv", "Demo.sub"));
        Assert.False(SmbRules.IsSidecarSubtitleForVideo("Demo.mkv", "Demo.xml"));
        Assert.Equal("application/x-subrip", SmbRules.InferSidecarSubtitleMimeType("Demo.srt"));
        Assert.Equal("text/x-ssa", SmbRules.InferSidecarSubtitleMimeType("Demo.zh.ass"));
        Assert.Equal("text/vtt", SmbRules.InferSidecarSubtitleMimeType("Demo.vtt"));
        Assert.Equal("", SmbRules.InferSidecarSubtitleMimeType("Demo.sup"));
        Assert.Equal("", SmbRules.InferSidecarSubtitleMimeType("Demo.xml"));

        // Server identity check for isolating history/recents on host/port/auth/user changes (guest name edits preserved)
        Assert.True(SmbRules.IsSameServerIdentity("nas1.local", 445, SmbRules.AuthGuest, "", "", "nas1.local", 445, SmbRules.AuthGuest, "", ""));
        Assert.False(SmbRules.IsSameServerIdentity("nas1.local", 445, SmbRules.AuthGuest, "", "", "nas2.local", 445, SmbRules.AuthGuest, "", ""));
        Assert.True(SmbRules.IsSameServerIdentity("nas1.local", 445, SmbRules.AuthPassword, "WORKGROUP", "alice", "NAS1.local", 445, SmbRules.AuthPassword, "workgroup", "alice"));
        Assert.False(SmbRules.IsSameServerIdentity("nas1.local", 445, SmbRules.AuthPassword, "", "alice", "nas1.local", 445, SmbRules.AuthPassword, "", "bob"));

        Assert.True(SmbRules.IsPrivateLanHost(string.Join(".", "192", "168", "1", "76")));
        Assert.True(SmbRules.IsPrivateLanHost(string.Join(".", "10", "0", "0", "5")));
        Assert.True(SmbRules.IsPrivateLanHost(string.Join(".", "172", "20", "1", "2")));
        Assert.True(SmbRules.IsPrivateLanHost("nas1"));
        Assert.True(SmbRules.IsPrivateLanHost("nas1.local"));
        Assert.False(SmbRules.IsPrivateLanHost("8.8.8.8"));
        Assert.False(SmbRules.IsPrivateLanHost("example.com"));

        var items = new List<SmbDirectoryItem>
        {
            new SmbDirectoryItem { Name = "b.mp4", IsDirectory = false, SizeBytes = 500, ModifiedUtcMs = 1000 },
            new SmbDirectoryItem { Name = "FolderB", IsDirectory = true, ModifiedUtcMs = 0 },
            new SmbDirectoryItem { Name = "a.mkv", IsDirectory = false, SizeBytes = 2000, ModifiedUtcMs = 3000 },
            new SmbDirectoryItem { Name = "FolderA", IsDirectory = true, ModifiedUtcMs = 2000 }
        };
        var bySize = SmbRules.SortEntries(items, SmbSortMode.SizeDesc);
        Assert.True(bySize[0].IsDirectory && bySize[1].IsDirectory);
        Assert.Equal("a.mkv", bySize[2].Name);
        Assert.Equal("b.mp4", bySize[3].Name);

        var newest = SmbRules.SortEntries(items, SmbSortMode.Newest);
        Assert.Equal("FolderA", newest[0].Name);
        Assert.Equal("FolderB", newest[1].Name); // Missing timestamp sorts after valid timestamp
        Assert.Equal("a.mkv", newest[2].Name);

        SmbRules.ComputePageSlice(205, 2, 100, out int start, out int count, out int pages, out bool prev, out bool next);
        Assert.Equal(100, start);
        Assert.Equal(100, count);
        Assert.Equal(3, pages);
        Assert.True(prev);
        Assert.True(next);
    }
}
