using ABPlayer;
using Xunit;

public class CatalogPaginationRulesRegressions
{
    [Fact]
    public void OverlappingPageAutoSkipsBeforeCoolingDownInsteadOfWipingCursor()
    {
        var first = CatalogPaginationRules.ResolveAppend(
            previousCursor: "3",
            reportedNextCursor: "4",
            rawItemCount: 16,
            addedCount: 0,
            skippedPages: 0,
            keepStalledCursorForRetry: false,
            deferEmptyPageToUnderfilledChain: false);
        Assert.Equal(CatalogAppendAction.AutoSkipNext, first.Action);
        Assert.Equal("4", first.NextCursor);
        Assert.False(first.ShouldNotifyEmpty);

        var exhausted = CatalogPaginationRules.ResolveAppend(
            previousCursor: "5",
            reportedNextCursor: "6",
            rawItemCount: 16,
            addedCount: 0,
            skippedPages: CatalogPaginationRules.MaxSkippedEmptyPages,
            keepStalledCursorForRetry: false,
            deferEmptyPageToUnderfilledChain: false);
        Assert.Equal(CatalogAppendAction.CooldownRetry, exhausted.Action);
        Assert.Equal("6", exhausted.NextCursor);
        Assert.True(exhausted.ShouldNotifyEmpty);
    }

    [Fact]
    public void StalledCursorStopsForStandardSourcesAndCoolsDownForExternal()
    {
        var standard = CatalogPaginationRules.ResolveAppend(
            previousCursor: "c1",
            reportedNextCursor: "c1",
            rawItemCount: 12,
            addedCount: 0,
            skippedPages: 0,
            keepStalledCursorForRetry: false,
            deferEmptyPageToUnderfilledChain: false);
        Assert.Equal(CatalogAppendAction.Done, standard.Action);
        Assert.Equal("", standard.NextCursor);

        var external = CatalogPaginationRules.ResolveAppend(
            previousCursor: "c1",
            reportedNextCursor: "c1",
            rawItemCount: 12,
            addedCount: 0,
            skippedPages: 0,
            keepStalledCursorForRetry: true,
            deferEmptyPageToUnderfilledChain: false);
        Assert.Equal(CatalogAppendAction.CooldownRetry, external.Action);
        Assert.Equal("c1", external.NextCursor);
        Assert.True(external.ShouldNotifyEmpty);
    }

    [Fact]
    public void UnderfilledSparseFilterDefersToAutoChainWithoutCooldown()
    {
        var sparse = CatalogPaginationRules.ResolveAppend(
            previousCursor: "2",
            reportedNextCursor: "3",
            rawItemCount: 0,
            addedCount: 0,
            skippedPages: 0,
            keepStalledCursorForRetry: false,
            deferEmptyPageToUnderfilledChain: true);
        Assert.Equal(CatalogAppendAction.Done, sparse.Action);
        Assert.Equal("3", sparse.NextCursor);
        Assert.False(sparse.ShouldNotifyEmpty);
    }

    [Fact]
    public void ZeroSkipBudgetCoolsDownImmediatelyWithoutMultiplyingInnerRetries()
    {
        var res = CatalogPaginationRules.ResolveAppend(
            previousCursor: "2",
            reportedNextCursor: "3",
            rawItemCount: 0,
            addedCount: 0,
            skippedPages: 0,
            keepStalledCursorForRetry: false,
            deferEmptyPageToUnderfilledChain: false,
            maxSkippedEmptyPages: 0);
        Assert.Equal(CatalogAppendAction.CooldownRetry, res.Action);
        Assert.Equal("3", res.NextCursor);
        Assert.True(res.ShouldNotifyEmpty);
    }

    [Theory]
    [InlineData(129, 1004)]
    [InlineData(3, 1003)]
    [InlineData(1, 1005)]
    [InlineData(119, 1007)]
    [InlineData(4, 1008)]
    [InlineData(36, 1010)]
    [InlineData(188, 1012)]
    [InlineData(160, 1015)]
    [InlineData(155, 1014)]
    [InlineData(211, 1020)]
    [InlineData(217, 1024)]
    [InlineData(181, 1001)]
    [InlineData(1004, 1004)]
    [InlineData(0, 0)]
    public void LegacyBilibiliPartitionsMapToWorkingRegionFeedIds(int legacyRid, int expectedFeedId) =>
        Assert.Equal(expectedFeedId, CatalogPaginationRules.MapBilibiliRegionFeedId(legacyRid));

    [Theory]
    [InlineData("Oculus Quest", true, true)]
    [InlineData("Oculus Quest 3", true, true)]
    [InlineData("Oculus Quest 3S", true, true)]
    [InlineData("Meta Quest 3", true, true)]
    [InlineData("Meta Quest 3S", true, true)]
    [InlineData("panther", true, true)]
    [InlineData("eureka", true, true)]
    [InlineData("PICO 4 Ultra", true, true)]
    [InlineData("Google Pixel 8", true, false)]
    [InlineData("Oculus Quest 3", false, false)]
    [InlineData("", true, false)]
    public void DetectsQuestAndPicoHeadsetsForSoftKeyboardOverride(string model, bool isAndroid, bool expected) =>
        Assert.Equal(expected, CatalogPaginationRules.ShouldForceTouchScreenKeyboard(model, isAndroid));

    [Fact]
    public void ManagedKeyboardEscalatesColdStartFromNudgeToSingleReopenWithoutPrematureClose()
    {
        // Early startup while overlay has not yet appeared -> wait patiently
        Assert.Equal(
            ManagedKeyboardTickAction.KeepOpen,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.10f, ManagedKeyboardStatus.Visible, keyboardActive: true,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: false, sawFocusReturn: false,
                textChanged: false, imeNudged: false, retryCount: 0));

        // Still no overlay/focus loss after nudge delay -> nudge Android InputMethodManager once
        Assert.Equal(
            ManagedKeyboardTickAction.NudgeIme,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.28f, ManagedKeyboardStatus.Visible, keyboardActive: true,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: false, sawFocusReturn: false,
                textChanged: false, imeNudged: false, retryCount: 0));

        // After nudge, wait until cold retry delay before reopening
        Assert.Equal(
            ManagedKeyboardTickAction.KeepOpen,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.40f, ManagedKeyboardStatus.Visible, keyboardActive: true,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: false, sawFocusReturn: false,
                textChanged: false, imeNudged: true, retryCount: 0));

        // Still no overlay/focus loss at cold retry delay -> perform one clean reopen
        Assert.Equal(
            ManagedKeyboardTickAction.RetryReopen,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.56f, ManagedKeyboardStatus.Visible, keyboardActive: true,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: false, sawFocusReturn: false,
                textChanged: false, imeNudged: true, retryCount: 0));

        // After single auto retry exhausted, keep active dialog open instead of loop-reopening
        Assert.Equal(
            ManagedKeyboardTickAction.KeepOpen,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.80f, ManagedKeyboardStatus.Visible, keyboardActive: true,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: false, sawFocusReturn: false,
                textChanged: false, imeNudged: true, retryCount: 1));
    }

    [Fact]
    public void ManagedKeyboardProtectsColdStartupCanceledAndCommitsOrCancelsAfterOverlayShown()
    {
        // Cold-start transient Canceled/LostFocus before overlay ever appeared -> hold then retry once
        Assert.Equal(
            ManagedKeyboardTickAction.KeepOpen,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.08f, ManagedKeyboardStatus.LostFocus, keyboardActive: false,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: false, sawFocusReturn: false,
                textChanged: false, imeNudged: false, retryCount: 0));

        Assert.Equal(
            ManagedKeyboardTickAction.RetryReopen,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.30f, ManagedKeyboardStatus.Canceled, keyboardActive: false,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: false, sawFocusReturn: false,
                textChanged: false, imeNudged: false, retryCount: 0));

        // Once retry budget is exhausted and grace passes, close cleanly so field does not hang
        Assert.Equal(
            ManagedKeyboardTickAction.CancelAndClose,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.65f, ManagedKeyboardStatus.Canceled, keyboardActive: false,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: false, sawFocusReturn: false,
                textChanged: false, imeNudged: true, retryCount: 1));

        // Once Horizon OS focus loss confirmed overlay appeared, Done/Canceled/LostFocus act cleanly
        Assert.Equal(
            ManagedKeyboardTickAction.KeepOpen,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.20f, ManagedKeyboardStatus.LostFocus, keyboardActive: true,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: true, sawFocusReturn: false,
                textChanged: false, imeNudged: false, retryCount: 0));

        Assert.Equal(
            ManagedKeyboardTickAction.FinishWithoutSubmit,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.25f, ManagedKeyboardStatus.LostFocus, keyboardActive: false,
                globalVisible: false, sawOverlayVisible: false, sawFocusLoss: true, sawFocusReturn: true,
                textChanged: false, imeNudged: false, retryCount: 0));

        Assert.Equal(
            ManagedKeyboardTickAction.CancelAndClose,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 0.90f, ManagedKeyboardStatus.Canceled, keyboardActive: false,
                globalVisible: false, sawOverlayVisible: true, sawFocusLoss: true, sawFocusReturn: true,
                textChanged: true, imeNudged: false, retryCount: 0));

        Assert.Equal(
            ManagedKeyboardTickAction.CommitAndClose,
            CatalogPaginationRules.EvaluateManagedKeyboardTick(
                elapsedSeconds: 1.20f, ManagedKeyboardStatus.Done, keyboardActive: false,
                globalVisible: false, sawOverlayVisible: true, sawFocusLoss: true, sawFocusReturn: true,
                textChanged: true, imeNudged: false, retryCount: 0));
    }

    [Theory]
    [InlineData(false, 200, -352, true, ShortSourceFailureAction.ConsumeAndContinue)]
    [InlineData(false, 200, -412, true, ShortSourceFailureAction.ConsumeAndContinue)]
    [InlineData(false, 200, -799, true, ShortSourceFailureAction.ConsumeAndContinue)]
    [InlineData(false, 403, -1, true, ShortSourceFailureAction.ConsumeAndContinue)]
    [InlineData(false, 200, -352, false, ShortSourceFailureAction.RetryKeepHead)]
    [InlineData(false, 403, -1, false, ShortSourceFailureAction.RetryKeepHead)]
    [InlineData(false, 0, -1, true, ShortSourceFailureAction.RetryKeepHead)]
    [InlineData(false, 412, -1, true, ShortSourceFailureAction.RetryKeepHead)]
    [InlineData(false, 429, -1, true, ShortSourceFailureAction.RetryKeepHead)]
    [InlineData(false, 503, -1, true, ShortSourceFailureAction.RetryKeepHead)]
    [InlineData(false, 404, -404, true, ShortSourceFailureAction.ConsumeAndContinue)]
    [InlineData(true, 404, -1, true, ShortSourceFailureAction.HardExhaustRegion)]
    [InlineData(true, 200, -404, true, ShortSourceFailureAction.HardExhaustRegion)]
    [InlineData(true, 200, -352, true, ShortSourceFailureAction.RetryRefundRegion)]
    [InlineData(true, 403, -1, true, ShortSourceFailureAction.RetryRefundRegion)]
    [InlineData(true, 200, 0, true, ShortSourceFailureAction.RetryRefundRegion)]
    [InlineData(true, 503, -1, true, ShortSourceFailureAction.RetryRefundRegion)]
    public void ClassifyShortSourceFailureAllowsFallbackWhileProtectingRegionFeed(
        bool isRegionFeed, long httpCode, int apiCode, bool hasFallback, ShortSourceFailureAction expected) =>
        Assert.Equal(expected, CatalogPaginationRules.ClassifyShortSourceFailure(isRegionFeed, httpCode, apiCode, hasFallback));

    [Theory]
    [InlineData("https://live.bilibili.com/p/eden/area-tags?parentAreaId=1&areaId=21", true, 1, 21)]
    [InlineData("https://live.bilibili.com/p/eden/area-tags?parentAreaId=6&areaId=0", true, 6, 0)]
    [InlineData("https://live.bilibili.com/p/eden/area-tags?parentAreaId=9&areaId=371#top", true, 9, 371)]
    [InlineData("/p/eden/area-tags?parent_area_id=14&area_id=0", true, 14, 0)]
    [InlineData("https://live.bilibili.com/all", false, 0, 0)]
    [InlineData("https://live.bilibili.com/p/eden/area-tags?parentAreaId=0&areaId=21", false, 0, 0)]
    [InlineData("", false, 0, 0)]
    public void TryParseLiveAreaLinkExtractsParentAndSubAreaIds(
        string link, bool expectedOk, int expectedParent, int expectedArea)
    {
        bool ok = CatalogPaginationRules.TryParseLiveAreaLink(link, out int parentId, out int areaId);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedParent, parentId);
        Assert.Equal(expectedArea, areaId);
    }

    [Theory]
    [InlineData(1, 30, 205, 30, 50, true)]
    [InlineData(7, 25, 205, 30, 50, false)]
    [InlineData(1, 29, 2176, 30, 50, true)]
    [InlineData(1, 30, 0, 30, 50, true)]
    [InlineData(1, 12, 0, 30, 50, false)]
    [InlineData(50, 30, 5000, 30, 50, false)]
    [InlineData(2, 0, 205, 30, 50, false)]
    public void HasMoreLiveAreaPagesHandlesTotalCountAndEndBoundaries(
        int pageNum, int rawCount, long totalCount, int pageSize, int maxPages, bool expected) =>
        Assert.Equal(expected, CatalogPaginationRules.HasMoreLiveAreaPages(pageNum, rawCount, totalCount, pageSize, maxPages));

    [Theory]
    [InlineData("area:1", true, 1)]
    [InlineData("area:2", true, 2)]
    [InlineData("AREA:15", true, 15)]
    [InlineData("area:0", false, 0)]
    [InlineData("area:-1", false, 0)]
    [InlineData("2", false, 0)]
    [InlineData("", false, 0)]
    public void TryParseLiveAreaCursorParsesPositiveAreaPages(string cursor, bool expectedOk, int expectedPage)
    {
        bool ok = CatalogPaginationRules.TryParseLiveAreaCursor(cursor, out int areaPage);
        Assert.Equal(expectedOk, ok);
        if (expectedOk) Assert.Equal(expectedPage, areaPage);
    }

    [Theory]
    [InlineData(1, 1, 1, true, 0, 0, 29, 20, false)]    // PlayMode fixture (1 live + 1 offline)
    [InlineData(1, 10, 10, false, 35, 0, 29, 20, true)] // GetWebList capped at 10 while 35 live
    [InlineData(1, 35, 35, false, 35, 0, 29, 20, false)]// GetWebList returned all 35 live on page 1
    [InlineData(1, 9, 10, false, 0, 0, 29, 20, true)]   // Count omitted, 10 raw rows (1 dup) hit 10-item cap
    [InlineData(1, 7, 7, false, 0, 0, 29, 20, false)]   // Count omitted, below 10-item cap
    [InlineData(2, 29, 29, false, 45, 10, 29, 20, true)]// following page 1 of 45 live
    [InlineData(2, 28, 29, false, 0, 0, 29, 20, true)]  // 29 raw rows with 1 intra-page dup still full page
    [InlineData(3, 16, 16, true, 45, 10, 29, 20, false)]// saw offline entries -> end of live anchors
    [InlineData(3, 16, 16, false, 45, 10, 29, 20, false)]// 2*29 >= 45 live
    [InlineData(2, 12, 12, false, 0, 0, 29, 20, false)] // short page with unknown count
    [InlineData(20, 29, 29, false, 999, 50, 29, 20, false)] // hit maxPages cap
    public void HasMoreLiveFollowingPagesStopsCleanlyAtLiveBoundary(
        int pageNum, int liveAdded, int rawRows, bool sawOffline, long liveCount, long totalPage, int pageSize, int maxPages, bool expected) =>
        Assert.Equal(expected, CatalogPaginationRules.HasMoreLiveFollowingPages(pageNum, liveAdded, rawRows, sawOffline, liveCount, totalPage, pageSize, maxPages));

    [Theory]
    [InlineData(1600f, 1500f, 3200f, 1000f, 620f, true)]    // normal scroll within 1.5 rows of bottom
    [InlineData(26000f, 25900f, 30000f, 1000f, 620f, false)]// long list (p.y=0.10 < 0.16) still 3000px above bottom -> NO cascade!
    [InlineData(28500f, 28400f, 30000f, 1000f, 620f, true)] // long list actually within 500px of bottom -> trigger
    [InlineData(28500f, 28600f, 30000f, 1000f, 620f, false)]// scrolling upward near bottom -> NO trigger
    [InlineData(28500f, 28500.5f, 30000f, 1000f, 620f, false)]// slow 90Hz upward thumbstick (-0.5px/frame) -> NO trigger
    [InlineData(28500f, 28500f, 30000f, 1000f, 620f, false)]// stationary callback above bottom -> NO trigger
    [InlineData(29000f, 29000f, 30000f, 1000f, 620f, true)] // programmatic jump/stay at exact bottom
    [InlineData(0f, 0f, 30000f, 1000f, 620f, false)]        // top of list -> NO trigger
    [InlineData(100f, 0f, 800f, 1000f, 620f, false)]        // short content <= viewport (handled by onScrollPastEnd)
    public void ShouldTriggerScrollAppendUsesBoundedPixelsAndIgnoresUpwardScroll(
        float curY, float prevY, float contentHeight, float viewportHeight, float thresholdPx, bool expected) =>
        Assert.Equal(expected, CatalogPaginationRules.ShouldTriggerScrollAppend(curY, prevY, contentHeight, viewportHeight, thresholdPx));
}
