using ABPlayer;
using Xunit;

public sealed class BilibiliCoverStoreTests
{
    const string Host = "https://i1.hdslb.com";
    const string Path = "/bfs/archive/0123456789abcdef0123456789abcdef01234567.jpg@960w.jpg";

    [Theory]
    [InlineData(Host + Path, true)]
    [InlineData(Host + "/bfs/face/0123456789abcdef0123456789abcdef01234567.png@160w.png", true)]
    [InlineData(Host + Path + "?auth=secret", false)]
    [InlineData(Host + Path + "#fragment", false)]
    [InlineData(Host + ".test" + Path, false)]
    [InlineData("https://user@i1.hdslb.com" + Path, false)]
    [InlineData("http://i1.hdslb.com" + Path, false)]
    [InlineData("file:///tmp" + Path, false)]
    [InlineData(Host + "/bfs/archive/mutable.jpg@960w.jpg", false)]
    public void OnlyPublicContentAddressedThumbnails(string url, bool expected) =>
        Assert.Equal(expected, BilibiliCoverStore.Eligible(url));

    [Theory]
    [InlineData("public, max-age=86400", true)]
    [InlineData("public, no-store", false)]
    [InlineData("NO-CACHE", false)]
    [InlineData("Private, max-age=600", false)]
    [InlineData("max-age = 0, must-revalidate", false)]
    public void HonorsCacheRestrictions(string header, bool expected) =>
        Assert.Equal(expected, BilibiliCoverStore.Cacheable(header));
}
