using System.Collections.Generic;
using ABPlayer;
using Xunit;

public sealed class BrowserBookmarkTests
{
    [Fact]
    public void BuiltInPresetsContainCommonVideoSites()
    {
        Assert.True(BrowserBookmarkRules.BuiltInPresets.Length >= 8);
        Assert.Contains(BrowserBookmarkRules.BuiltInPresets, b => b.Name == "B站" && b.Url == "https://www.bilibili.com");
        Assert.Contains(BrowserBookmarkRules.BuiltInPresets, b => b.Name == "YouTube" && b.Url == "https://www.youtube.com");
        Assert.Contains(BrowserBookmarkRules.BuiltInPresets, b => b.Name == "腾讯视频" && b.Url == "https://v.qq.com");
        Assert.Contains(BrowserBookmarkRules.BuiltInPresets, b => b.Name == "爱奇艺" && b.Url == "https://www.iqiyi.com");
        Assert.Contains(BrowserBookmarkRules.BuiltInPresets, b => b.Name == "优酷" && b.Url == "https://www.youku.com");
    }

    [Fact]
    public void RejectsUnsafeSchemesAndUserinfo()
    {
        Assert.False(BrowserBookmarkRules.TryNormalizeUrl("javascript:alert(1)", out _));
        Assert.False(BrowserBookmarkRules.TryNormalizeUrl("file:///etc/passwd", out _));
        Assert.False(BrowserBookmarkRules.TryNormalizeUrl("https://user:pass@example.com/v", out _));
        Assert.True(BrowserBookmarkRules.TryNormalizeUrl("https://www.bilibili.com/video/BV1GJ411x7h7", out string ok));
        Assert.Equal("https://www.bilibili.com/video/BV1GJ411x7h7", ok);
    }

    [Fact]
    public void ToggleSerializeAndMergeCustomBookmarks()
    {
        var empty = new List<BrowserBookmark>();
        Assert.True(BrowserBookmarkRules.ToggleCustom(empty, "https://example.org/watch?v=1", "我的常看站\t测试", out var list1, out bool added1));
        Assert.True(added1);
        Assert.Single(list1);
        Assert.Equal("我的常看站 测试", list1[0].Name);
        Assert.True(BrowserBookmarkRules.Contains(list1, "https://example.org/watch?v=1"));

        string saved = BrowserBookmarkRules.SerializeCustom(list1);
        var restored = BrowserBookmarkRules.DeserializeCustom(saved);
        Assert.Single(restored);
        Assert.Equal("https://example.org/watch?v=1", restored[0].Url);

        var merged = BrowserBookmarkRules.MergeDisplayList(restored);
        Assert.Equal("https://example.org/watch?v=1", merged[0].Url);
        Assert.False(merged[0].BuiltIn);
        Assert.True(merged[1].BuiltIn);

        Assert.True(BrowserBookmarkRules.ToggleCustom(restored, "https://EXAMPLE.ORG/watch?v=1", "x", out var list2, out bool added2));
        Assert.False(added2);
        Assert.Empty(list2);
    }

    [Fact]
    public void EnforcesMaxCustomBookmarkCap()
    {
        var list = new List<BrowserBookmark>();
        for (int i = 0; i < BrowserBookmarkRules.MaxCustomBookmarks + 5; i++)
        {
            Assert.True(BrowserBookmarkRules.ToggleCustom(list, $"https://site{i}.example.org/", $"站点{i}", out list, out bool added));
            Assert.True(added);
        }
        Assert.Equal(BrowserBookmarkRules.MaxCustomBookmarks, list.Count);
        Assert.Equal("https://site28.example.org/", list[0].Url);
    }

    [Fact]
    public void FirstPageReturnsHomeAndEmptyViewCannotReceiveWebInput()
    {
        var first = BrowserBookmarkRules.ResolveNavControls(false, true, false, false);
        Assert.Equal(BrowserBackAction.ShowHome, first.BackAction);
        Assert.True(first.BackInteractable);
        var empty = BrowserBookmarkRules.ResolveNavControls(false, false, false, false);
        Assert.False(empty.WebInputEnabled);
        Assert.False(empty.ShowBiliHandoff);
        Assert.False(empty.BackInteractable);
    }

    [Fact]
    public void WelcomeHomeBlocksWebInputReloadAndRestoresPageOnHistoryNav()
    {
        // Fresh welcome home before any page is loaded: everything web-facing is disabled.
        var freshHome = BrowserBookmarkRules.ResolveNavControls(
            showingWelcome: true, hasPage: false, webCanGoBack: false, webCanGoForward: false);
        Assert.False(freshHome.BackInteractable);
        Assert.False(freshHome.ForwardInteractable);
        Assert.False(freshHome.ReloadInteractable);
        Assert.False(freshHome.WebInputEnabled);
        Assert.False(freshHome.ShowBiliHandoff);

        // Welcome home over a loaded page: Back resumes the hidden page, Reload/input stay blocked, Forward follows web forward.
        var homeOverPage = BrowserBookmarkRules.ResolveNavControls(
            showingWelcome: true, hasPage: true, webCanGoBack: false, webCanGoForward: false);
        Assert.True(homeOverPage.BackInteractable);
        Assert.Equal(BrowserBackAction.ResumePage, homeOverPage.BackAction);
        Assert.False(homeOverPage.ForwardInteractable);
        Assert.False(homeOverPage.ReloadInteractable);
        Assert.False(homeOverPage.WebInputEnabled);
        Assert.False(homeOverPage.ShowBiliHandoff);

        var homeWithForward = BrowserBookmarkRules.ResolveNavControls(
            showingWelcome: true, hasPage: true, webCanGoBack: true, webCanGoForward: true);
        Assert.Equal(BrowserBackAction.ResumePage, homeWithForward.BackAction);
        Assert.True(homeWithForward.ForwardInteractable);
        Assert.Equal(BrowserForwardAction.ResumeAndWebForward, homeWithForward.ForwardAction);
        Assert.False(homeWithForward.ReloadInteractable);

        // Active webpage: normal web history, reload, input, and Bilibili handoff enabled.
        var onPage = BrowserBookmarkRules.ResolveNavControls(
            showingWelcome: false, hasPage: true, webCanGoBack: true, webCanGoForward: false);
        Assert.True(onPage.BackInteractable);
        Assert.Equal(BrowserBackAction.WebBack, onPage.BackAction);
        Assert.False(onPage.ForwardInteractable);
        Assert.True(onPage.ReloadInteractable);
        Assert.True(onPage.WebInputEnabled);
        Assert.True(onPage.ShowBiliHandoff);
    }
}
