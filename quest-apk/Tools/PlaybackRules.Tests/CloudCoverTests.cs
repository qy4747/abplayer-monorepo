using System;
using System.Collections.Generic;
using ABPlayer;
using Xunit;

public sealed class CloudCoverTests
{
    [Theory]
    [InlineData("试映 1-poster")]
    [InlineData("试映 1.poster")]
    [InlineData("试映 1-cover")]
    [InlineData("试映 1-thumb")]
    [InlineData("试映 1.MKV")]
    public void MatchesOnlyThisMovieAndPrefersExactName(string alternate)
    {
        var images = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            { ["poster"] = "shared", [alternate] = "alternate" };
        Assert.True(CloudDriveRules.TryFindPoster(images, "试映 1.mkv", out var match));
        Assert.Equal("alternate", match);
        Assert.False(CloudDriveRules.TryFindPoster(images, "试映 11.mkv", out _));
        images["试映 1"] = "exact";
        Assert.True(CloudDriveRules.TryFindPoster(images, "试映 1.mkv", out match));
        Assert.Equal("exact", match);
    }

    [Theory]
    [InlineData("/thumb/a.jpg?sign=abc%2F", "https://nas.test/list/thumb/a.jpg?sign=abc%2F")]
    [InlineData("thumb/a.jpg", "https://nas.test/list/thumb/a.jpg")]
    [InlineData("/list/thumb/a.jpg", "https://nas.test/list/thumb/a.jpg")]
    [InlineData("//cdn.test/img.png", "https://cdn.test/img.png")]
    [InlineData("https://cdn.test/img.png", "https://cdn.test/img.png")]
    [InlineData("../escape.jpg", "")]
    [InlineData("file:///tmp/movie.mkv", "")]
    [InlineData("https://name@nas.test/x", "")]
    [InlineData("", "")]
    public void ResolvesServerThumbnailsWithoutLeavingItsRelativeBase(string raw, string expected) =>
        Assert.Equal(expected, CloudDriveRules.ThumbnailUrl(raw, "https://nas.test/list"));
}
