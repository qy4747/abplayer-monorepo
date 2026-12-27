using System.Collections.Generic;
using System.Linq;
using ABPlayer;
using Xunit;

public class CloudDirectoryRegressions
{
    [Fact]
    public void SortWholeDirectoryBeforePagingAndKeepSelectedSiblingAcrossBoundary()
    {
        var rows = Enumerable.Range(1, 205).Reverse().Select(n => $"第{n}集.mp4").ToList();
        var times = rows.Select((name, i) => (name, i)).ToDictionary(p => p.name, p => (long)p.i + 1);
        foreach (var sort in new[] { CloudSort.NameAscending, CloudSort.NameDescending, CloudSort.Oldest, CloudSort.Newest })
        {
            var directory = CloudDriveRules.OrderDirectory(rows, sort, _ => false, s => s, s => s, times);
            var pages = new List<string>();
            for (int page = 1; page <= 3; page++)
            {
                var range = CloudDriveRules.PageRange(directory.Count, page);
                Assert.Equal(page != 3, range.HasNext);
                pages.AddRange(directory.GetRange(range.Start, range.Count));
            }
            Assert.Equal(directory, pages);
            Assert.Equal(205, pages.Distinct().Count());
            bool ascending = sort == CloudSort.NameAscending || sort == CloudSort.Newest;
            Assert.Equal(ascending ? "第100集.mp4" : "第106集.mp4", pages[99]);
            Assert.Equal(ascending ? "第101集.mp4" : "第105集.mp4", directory[directory.IndexOf(pages[99]) + 1]);
        }
        Assert.Equal((1, 0, 0, false), CloudDriveRules.PageRange(0, 2));
        Assert.Equal((2, 100, 1, false), CloudDriveRules.PageRange(101, int.MaxValue));
    }

    [Fact]
    public void FolderFirstWithNaturalNamesStableIdsAndUnknownTimesLast()
    {
        var rows = new[] {
            ("b", "第2集", false), ("z", "第10集", false), ("a", "第2集", false),
            ("c", "第1集", false), ("d", "第3集", false), ("f", "目录", true), ("g", "目录2", true)
        };
        var times = new Dictionary<string, long> { ["a"] = 20, ["b"] = 20, ["z"] = 20, ["d"] = 10, ["g"] = 10 };
        string Order(CloudSort mode) => string.Concat(CloudDriveRules.OrderDirectory(rows, mode,
            x => x.Item3, x => x.Item2, x => x.Item1, times).Select(x => x.Item1));
        Assert.Equal("fgcabdz", Order(CloudSort.NameAscending));
        Assert.Equal("gfzdabc", Order(CloudSort.NameDescending));
        Assert.Equal("gfabzdc", Order(CloudSort.Newest));
        Assert.Equal("gfdabzc", Order(CloudSort.Oldest));
    }

    [Fact]
    public void RemotePagingCountsRawRowsAndStopsAtBoundsOrWhenServerRepeats()
    {
        Assert.Equal((true, false), CloudDriveRules.NextBatch(1, 100, 100, 100, 101, null));
        Assert.Equal((false, false), CloudDriveRules.NextBatch(2, 101, 1, 1, 101, false));
        Assert.Equal((true, false), CloudDriveRules.NextBatch(1, 20, 20, 20, null, null));
        Assert.Equal((false, false), CloudDriveRules.NextBatch(2, 20, 0, 0, null, null));
        Assert.Equal((false, true), CloudDriveRules.NextBatch(2, 200, 100, 0, 500, true));
        Assert.Equal((false, true), CloudDriveRules.NextBatch(10, 5000, 500, 500, 5001, null));
        Assert.Equal((false, false), CloudDriveRules.NextBatch(10, 5000, 500, 500, 5000, false));
        Assert.Equal((false, true), CloudDriveRules.NextBatch(50, 1000, 20, 20, null, true));
        Assert.Equal((false, true), CloudDriveRules.NextBatch(2, 230, 30, 30, 300, false));
    }

    [Fact]
    public void NavigationRestoresParentOrderPageAndScroll()
    {
        var nav = new CloudDriveBrowser();
        nav.EnsureDrive("drive", "盘", "/");
        Assert.True(nav.ChangeSort(CloudSort.Newest));
        nav.ApplyPageMeta(1, 210, 100, true, false);
        Assert.True(nav.ChangePage(1));
        nav.Enter("/子", "子", 0.73f);
        Assert.Equal(CloudSort.Newest, nav.Sort);
        nav.ApplyPageMeta(2, 240, 100, true, true);
        Assert.True(nav.ChangeSort(CloudSort.NameDescending));
        Assert.Equal(1, nav.PageNumber);
        Assert.False(nav.Truncated);
        Assert.Equal(0.73f, nav.Up());
        Assert.Equal(2, nav.PageNumber);
        Assert.Equal(CloudSort.Newest, nav.Sort);
        Assert.False(nav.ChangeSort(CloudSort.Newest));
        Assert.Equal(2, nav.PageNumber);
    }

    [Fact]
    public void WebDavRequestsModificationTimeAndOnlyUsesSuccessfulProperties()
    {
        Assert.Contains("getlastmodified", WebDavXmlParser.PropfindBody);
        string Prop(string date, int status) => $"<propstat><prop><getlastmodified>{date}</getlastmodified></prop><status>HTTP/1.1 {status}</status></propstat>";
        string xml = "<multistatus xmlns='DAV:'><response><href>/dav/a.mp4</href>"
            + "<propstat><prop><displayname>第一集</displayname></prop><status>HTTP/1.1 200</status></propstat>"
            + Prop("Mon, 01 Jan 2024 00:00:00 GMT", 200) + Prop("Wed, 01 Jan 2025 00:00:00 GMT", 404)
            + "</response><response><href>/dav/b.mp4</href>" + Prop("invalid", 200) + "</response></multistatus>";
        Assert.True(WebDavXmlParser.TryParseMultiStatus(xml, "https://nas.test/dav", "/", out var files, out bool truncated, out var error), error);
        Assert.False(truncated);
        Assert.Equal("第一集", files[0].Name);
        Assert.Equal(1704067200000L, files[0].ModifiedUtcMs);
        Assert.Equal(0, files[1].ModifiedUtcMs);
    }

    [Fact]
    public void ProtocolTimeFormatsAnd115Ordering()
    {
        foreach (string raw in new[] { "2024-01-01T08:00:00+08:00", "1704067200", "1704067200000" })
            Assert.Equal(1704067200000L, CloudDriveRules.ModifiedUtcMs(raw));
        foreach (string raw in new[] { "0001-01-01T00:00:00Z", null, "", "unknown", "-50", "9223372036854775807" })
            Assert.Equal(0, CloudDriveRules.ModifiedUtcMs(raw));
        Assert.Equal("&o=file_name&asc=1", CloudDriveRules.SortQuery115(CloudSort.NameAscending));
        Assert.Equal("&o=file_name&asc=0", CloudDriveRules.SortQuery115(CloudSort.NameDescending));
        Assert.Equal("&o=user_utime&asc=1", CloudDriveRules.SortQuery115(CloudSort.Oldest));
        Assert.Equal("&o=user_utime&asc=0", CloudDriveRules.SortQuery115(CloudSort.Newest));
        Assert.Equal("", CloudDriveRules.SortQuery115(CloudSort.Provider));
    }
}
