using System.Collections.Generic;
using ABPlayer;
using Xunit;

public class TaskPlaylistRegressions
{
    sealed record FakeMedia(string Key, string Source, bool IsPcLocalSource, string Title);
    sealed record FakeJob(string Id, FakeMedia Media, string State, bool Full, bool Active, bool Retained);

    static TaskFilterProjection Project(FakeJob j) =>
        new(j.Media.Source, j.Media.IsPcLocalSource, j.State, j.Active, j.Full, j.Retained, j.Media.Title);

    static FakeJob[] MixedJobs() =>
    [
        new("job-a", new FakeMedia("bilibili|BV1a", "bilibili", false, "A Bili Full"), "ready_full", true, false, true),
        new("job-b", new FakeMedia("local|avm:17", "local", false, "B Avm Full"), "ready_full", true, false, false),
        new("job-c", new FakeMedia("bilibili|BV1c", "bilibili", false, "C Bili Realtime"), "ready_partial", false, true, false),
        new("job-d", new FakeMedia("local|avm:1073741825:1073741825", "local", true, "D Pc Folder"), "ready_full", true, false, false),
        new("job-e", new FakeMedia("bilibili|BV1e", "bilibili", false, "E Bili Failed"), "error", false, false, false),
        new("job-f", new FakeMedia("bilibili|BV1f", "bilibili", false, "F Bili Paused"), "paused", false, false, false),
    ];

    [Fact]
    public void FilteredBilibiliSourceExcludesAvmPcFolderAndUnplayableJobs()
    {
        var visible = TaskPlaylistRules.FilterAndSort(MixedJobs(), Project, "all", "bilibili");
        Assert.Equal(new[] { "job-c", "job-e", "job-a", "job-f" }, visible.ConvertAll(j => j.Id));

        var playlist = TaskPlaylistRules.BuildVisiblePlayablePlaylist(visible, Project, j => j.Media);
        Assert.Equal(new[] { "bilibili|BV1c", "bilibili|BV1a" }, playlist.ConvertAll(m => m.Key));

        // From first visible playable item (C), next steps directly to A (skipping hidden B=AVM and D=PC folder).
        Assert.True(TaskPlaylistRules.TryStepIndex(playlist.Count, 0, 1, out int nextIdx, out string hint));
        Assert.Equal(1, nextIdx);
        Assert.Null(hint);
        Assert.Equal("bilibili|BV1a", playlist[nextIdx].Key);

        // Previous from index 0 reports start boundary.
        Assert.False(TaskPlaylistRules.TryStepIndex(playlist.Count, 0, -1, out _, out string prevHint));
        Assert.Equal(TaskPlaylistRules.FirstItemBoundaryHint, prevHint);

        // Next from index 1 reports end boundary (does not cross into hidden AVM/PC folder jobs).
        Assert.False(TaskPlaylistRules.TryStepIndex(playlist.Count, 1, 1, out _, out string endHint));
        Assert.Equal(TaskPlaylistRules.LastItemBoundaryHint, endHint);
    }

    [Fact]
    public void SingleRemainingFilteredItemReportsSingleBoundaryInBothDirections()
    {
        // Only job-a matches bilibili + retained.
        var visible = TaskPlaylistRules.FilterAndSort(MixedJobs(), Project, "retained", "bilibili");
        var playlist = TaskPlaylistRules.BuildVisiblePlayablePlaylist(visible, Project, j => j.Media);

        Assert.Single(playlist);
        Assert.Equal("bilibili|BV1a", playlist[0].Key);

        Assert.False(TaskPlaylistRules.TryStepIndex(playlist.Count, 0, 1, out int nextIdx, out string nextHint));
        Assert.Equal(-1, nextIdx);
        Assert.Equal(TaskPlaylistRules.SingleItemBoundaryHint, nextHint);

        Assert.False(TaskPlaylistRules.TryStepIndex(playlist.Count, 0, -1, out int prevIdx, out string prevHint));
        Assert.Equal(-1, prevIdx);
        Assert.Equal(TaskPlaylistRules.SingleItemBoundaryHint, prevHint);
    }

    [Fact]
    public void AvmLibraryAndPcFolderFiltersAreMutuallyExclusive()
    {
        var avmOnly = TaskPlaylistRules.FilterAndSort(MixedJobs(), Project, "all", "local");
        Assert.Single(avmOnly);
        Assert.Equal("job-b", avmOnly[0].Id);

        var pcOnly = TaskPlaylistRules.FilterAndSort(MixedJobs(), Project, "all", "pc_folder");
        Assert.Single(pcOnly);
        Assert.Equal("job-d", pcOnly[0].Id);
    }

    [Fact]
    public void DesktopSubmittedLocalFileMapsToPcSideAndNeverMatchesAvmFilter()
    {
        // Mirrors CatalogMedia.IsDesktopLocalFile / IsPcLocalSource (Source == "local", MovieId <= 0).
        static bool IsPcLocalSource(string source, int movieId, int fileId)
        {
            const int firstPcFileId = 1 << 30;
            bool isPcFile = source == "local" && movieId >= firstPcFileId && movieId == fileId;
            bool isDesktopLocal = source == "local" && movieId <= 0;
            return isPcFile || isDesktopLocal;
        }

        var jobs = new[]
        {
            new FakeJob("job-desktop", new FakeMedia(@"local|D:\Videos\clip.mp4", "local", IsPcLocalSource("local", 0, 0), "Desktop Clip"), "ready_full", true, false, false),
            new FakeJob("job-pc", new FakeMedia("local|avm:1073741825:1073741825", "local", IsPcLocalSource("local", (1 << 30) + 1, (1 << 30) + 1), "PC Folder Clip"), "ready_full", true, false, false),
            new FakeJob("job-avm", new FakeMedia("local|avm:17", "local", IsPcLocalSource("local", 17, 0), "AVM Movie"), "ready_full", true, false, false),
        };

        var pcFiltered = TaskPlaylistRules.FilterAndSort(jobs, Project, "all", "pc_folder");
        Assert.Equal(new[] { "job-desktop", "job-pc" }, pcFiltered.ConvertAll(j => j.Id));

        var avmFiltered = TaskPlaylistRules.FilterAndSort(jobs, Project, "all", "local");
        Assert.Single(avmFiltered);
        Assert.Equal("job-avm", avmFiltered[0].Id);
    }

    [Fact]
    public void AllSourceFilterPreservesSortedPlayableOrderAcrossSources()
    {
        var visible = TaskPlaylistRules.FilterAndSort(MixedJobs(), Project, "all", "all");
        var playlist = TaskPlaylistRules.BuildVisiblePlayablePlaylist(visible, Project, j => j.Media);

        // Order: ready_partial (C) -> retained ready_full (A) -> non-retained ready_full sorted by title (B, D).
        Assert.Equal(
            new[] { "bilibili|BV1c", "bilibili|BV1a", "local|avm:17", "local|avm:1073741825:1073741825" },
            playlist.ConvertAll(m => m.Key));
    }

    [Fact]
    public void TryStepPartIndexStepsWithinSectionAndReportsEpisodeBoundaries()
    {
        var sections = new[] { "", "", "", "预告", "预告" };
        bool SameSection(int a, int b) => sections[a] == sections[b];

        // Forward and backward inside main section.
        Assert.True(TaskPlaylistRules.TryStepPartIndex(sections.Length, 0, 1, SameSection, out int nextIdx, out string nextHint));
        Assert.Equal(1, nextIdx);
        Assert.Null(nextHint);

        Assert.True(TaskPlaylistRules.TryStepPartIndex(sections.Length, 2, -1, SameSection, out int prevIdx, out string prevHint));
        Assert.Equal(1, prevIdx);
        Assert.Null(prevHint);

        // Start of episode list reports first-part boundary.
        Assert.False(TaskPlaylistRules.TryStepPartIndex(sections.Length, 0, -1, SameSection, out _, out string firstHint));
        Assert.Equal(TaskPlaylistRules.FirstPartBoundaryHint, firstHint);

        // End of main section does not cross into trailers and reports last-part boundary.
        Assert.False(TaskPlaylistRules.TryStepPartIndex(sections.Length, 2, 1, SameSection, out _, out string secEndHint));
        Assert.Equal(TaskPlaylistRules.LastPartBoundaryHint, secEndHint);

        // Single-part video returns false with no part boundary hint (caller falls through to playlist).
        Assert.False(TaskPlaylistRules.TryStepPartIndex(1, 0, 1, null, out _, out string singleHint));
        Assert.Null(singleHint);
    }

    [Fact]
    public void PartSwitchScopeSeparatesSourcesAndExternalModes()
    {
        Assert.Equal("bilibili", TaskPlaylistRules.ResolvePartSwitchScope("bilibili"));
        Assert.Equal("B站", TaskPlaylistRules.ResolvePartSwitchScopeLabel("bilibili"));

        Assert.Equal("ext_source:douyin", TaskPlaylistRules.ResolvePartSwitchScope("ext_source", "douyin"));
        Assert.Equal("抖音", TaskPlaylistRules.ResolvePartSwitchScopeLabel("ext_source:douyin"));

        Assert.Equal("ext_source:tvbox", TaskPlaylistRules.ResolvePartSwitchScope("ext_source", "tvbox"));
        Assert.Equal("影视", TaskPlaylistRules.ResolvePartSwitchScopeLabel("ext_source:tvbox"));

        Assert.Equal("ext_source:idj_shortdrama", TaskPlaylistRules.ResolvePartSwitchScope("ext_source", "idj_shortdrama"));
        Assert.Equal("i短剧", TaskPlaylistRules.ResolvePartSwitchScopeLabel("ext_source:idj_shortdrama"));

        Assert.Equal("emby", TaskPlaylistRules.ResolvePartSwitchScope("emby"));
        Assert.Equal("local", TaskPlaylistRules.ResolvePartSwitchScope("local"));
        Assert.Equal(TaskPlaylistRules.GlobalPartSwitchScope, TaskPlaylistRules.ResolvePartSwitchScope(""));
    }
}
