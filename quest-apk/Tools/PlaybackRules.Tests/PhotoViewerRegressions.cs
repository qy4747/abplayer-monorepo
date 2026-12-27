using System.Collections.Generic;
using ABPlayer;
using Xunit;

public class PhotoViewerRegressions
{
    [Fact]
    public void AdjacentPhotoSearchSkipsFolderEntriesInBothDirections()
    {
        // Folders have photoId == 0; photos have positive photoIds.
        int[] items = [0, 0, 101, 0, 102, 103, 0];

        Assert.Equal(-1, PhotoViewerRules.FindAdjacentPhotoIndex(items, 2, -1));
        Assert.Equal(4, PhotoViewerRules.FindAdjacentPhotoIndex(items, 2, 1));
        Assert.Equal(2, PhotoViewerRules.FindAdjacentPhotoIndex(items, 4, -1));
        Assert.Equal(5, PhotoViewerRules.FindAdjacentPhotoIndex(items, 4, 1));
        Assert.Equal(-1, PhotoViewerRules.FindAdjacentPhotoIndex(items, 5, 1));
    }

    [Fact]
    public void PositionSummaryAndCounterExcludeFoldersAndFormatMultiPage()
    {
        int[] items = [0, 11, 0, 12, 13];

        var first = PhotoViewerRules.SummarizePosition(items, 1);
        Assert.Equal(1, first.Ordinal);
        Assert.Equal(3, first.TotalInPage);
        Assert.False(first.HasPreviousInPage);
        Assert.True(first.HasNextInPage);
        Assert.Equal("1 / 3", PhotoViewerRules.FormatCounter(first, 1, 1));
        Assert.Equal("第 2/4 页 · 1 / 3", PhotoViewerRules.FormatCounter(first, 2, 4));

        var last = PhotoViewerRules.SummarizePosition(items, 4);
        Assert.Equal(3, last.Ordinal);
        Assert.True(last.HasPreviousInPage);
        Assert.False(last.HasNextInPage);
    }

    [Fact]
    public void PreloadOrderPrioritizesTravelDirectionAndPrunesOutOfWindowEntries()
    {
        int[] items = [0, 10, 20, 30, 40];

        // Moving forward on photo 20 -> preload 30 first, then 10.
        int[] forward = PhotoViewerRules.ResolvePreloadOrder(items, 2, +1);
        Assert.Equal(new[] { 30, 10 }, forward);

        // Moving backward on photo 20 -> preload 10 first, then 30.
        int[] backward = PhotoViewerRules.ResolvePreloadOrder(items, 2, -1);
        Assert.Equal(new[] { 10, 30 }, backward);

        // Cache keeps only immediate neighbors, never the active photo or distant photos.
        Assert.True(PhotoViewerRules.ShouldKeepPreloadedPhoto(30, 20, forward));
        Assert.True(PhotoViewerRules.ShouldKeepPreloadedPhoto(10, 20, forward));
        Assert.False(PhotoViewerRules.ShouldKeepPreloadedPhoto(20, 20, forward));
        Assert.False(PhotoViewerRules.ShouldKeepPreloadedPhoto(40, 20, forward));
    }

    [Fact]
    public void DepthVisualResolvesAllStatesForPcAndDevice()
    {
        var retry = PhotoViewerRules.ResolveDepthVisual(false, false, false, loadFailed: true, queued: false);
        Assert.Equal(PhotoDepthVisualKind.Retry, retry.Kind);
        Assert.Equal("重试", retry.ActionLabel);

        var queued = PhotoViewerRules.ResolveDepthVisual(true, false, false, loadFailed: false, queued: true);
        Assert.Equal(PhotoDepthVisualKind.Queued, queued.Kind);
        Assert.Equal("取消开启", queued.ActionLabel);

        var generating = PhotoViewerRules.ResolveDepthVisual(true, false, true, loadFailed: false, queued: false);
        Assert.Equal(PhotoDepthVisualKind.Generating, generating.Kind);

        var activePc = PhotoViewerRules.ResolveDepthVisual(true, true, false, loadFailed: false, queued: false);
        Assert.Equal(PhotoDepthVisualKind.Active, activePc.Kind);
        Assert.Equal("切回 2D", activePc.ActionLabel);
        Assert.Equal("关闭电脑 3D", activePc.Tooltip);

        var activeDevice = PhotoViewerRules.ResolveDepthVisual(true, true, true, loadFailed: false, queued: false);
        Assert.Equal("关闭端侧 3D", activeDevice.Tooltip);

        var readyOff = PhotoViewerRules.ResolveDepthVisual(false, true, false, loadFailed: false, queued: false);
        Assert.Equal(PhotoDepthVisualKind.Off, readyOff.Kind);
        Assert.Equal("切换 3D", readyOff.ActionLabel);

        var idleOff = PhotoViewerRules.ResolveDepthVisual(false, false, true, loadFailed: false, queued: false);
        Assert.Equal(PhotoDepthVisualKind.Off, idleOff.Kind);
        Assert.Equal("转 3D", idleOff.ActionLabel);
    }

    [Fact]
    public void CacheTransitionExtractsTargetBeforePruningForRoundTripABACacheHits()
    {
        int[] items = [10, 20, 30];
        var cache = new Dictionary<int, string>
        {
            [20] = "tex-B", // preloaded while viewing A (10)
        };
        var evicted = new List<string>();

        // Step A (10) -> B (20): B must hit cache before prune, and A is stashed as B's previous neighbor.
        var neighborsAtB = PhotoViewerRules.ResolvePreloadOrder(items, 1, +1);
        bool hitB = PhotoViewerRules.TransitionPreloadCache(
            cache, outgoingId: 10, outgoingValue: "tex-A", hasOutgoingValue: true,
            incomingId: 20, desiredNeighbors: neighborsAtB, out string gotB, evicted);

        Assert.True(hitB);
        Assert.Equal("tex-B", gotB);
        Assert.Empty(evicted);
        Assert.True(cache.ContainsKey(10));
        Assert.False(cache.ContainsKey(20));

        // Step B (20) -> A (10): A must hit cache immediately, and B is stashed as A's next neighbor.
        var neighborsAtA = PhotoViewerRules.ResolvePreloadOrder(items, 0, -1);
        bool hitA = PhotoViewerRules.TransitionPreloadCache(
            cache, outgoingId: 20, outgoingValue: gotB, hasOutgoingValue: true,
            incomingId: 10, desiredNeighbors: neighborsAtA, out string gotA, evicted);

        Assert.True(hitA);
        Assert.Equal("tex-A", gotA);
        Assert.Empty(evicted);
        Assert.True(cache.ContainsKey(20));

        // Step A (10) -> C (30) directly (with stale 10 outside C's immediate neighbor [20]): 10 must be evicted.
        var neighborsAtC = PhotoViewerRules.ResolvePreloadOrder(items, 2, +1);
        bool hitC = PhotoViewerRules.TransitionPreloadCache(
            cache, outgoingId: 10, outgoingValue: gotA, hasOutgoingValue: true,
            incomingId: 30, desiredNeighbors: neighborsAtC, out _, evicted);

        Assert.False(hitC);
        Assert.Equal(new[] { "tex-A" }, evicted);
        Assert.True(cache.ContainsKey(20));
        Assert.False(cache.ContainsKey(10));
    }

    [Fact]
    public void DisplaySizePreservesExtremeAspectRatiosWithoutStretching()
    {
        // Standard 16:9 matches video formula.
        PhotoViewerRules.ComputePhotoDisplaySize(16f / 9f, out float w16, out float h16);
        Assert.InRange(w16 / h16, 16f / 9f - 0.001f, 16f / 9f + 0.001f);

        // Ultra-tall screenshot (300 x 3000 -> aspect 0.1) must preserve 0.1 ratio instead of clamping to 0.2.
        PhotoViewerRules.ComputePhotoDisplaySize(0.1f, out float wTall, out float hTall);
        Assert.InRange(wTall / hTall, 0.099f, 0.101f);
        Assert.True(hTall <= 2.0f && wTall > 0f);

        // Ultra-wide panorama (5000 x 500 -> aspect 10.0) must preserve 10.0 ratio instead of clamping to 5.0.
        PhotoViewerRules.ComputePhotoDisplaySize(10f, out float wWide, out float hWide);
        Assert.InRange(wWide / hWide, 9.99f, 10.01f);
        Assert.True(wWide <= 2.8f && hWide > 0f);
    }

    [Fact]
    public void HandleHalfExtentsKeepSizeCollidersStrictlyClearOfMoveBarAcrossAllAspects()
    {
        foreach (float aspect in new[] { 0.1f, 0.2f, 9f / 16f, 16f / 9f, 10f })
        {
            PhotoViewerRules.ComputePhotoDisplaySize(aspect, out float w, out float h);
            PhotoViewerRules.ComputePhotoHandleHalfExtents(w, h, out float handleHalfW, out float handleHalfH);

            float rightHandleCenterX = handleHalfW - PhotoViewerRules.HandleCornerInsetX;
            float rightHandleColliderLeft = rightHandleCenterX - PhotoViewerRules.SizeHandleColliderHalfWidth;
            Assert.True(
                rightHandleColliderLeft >= PhotoViewerRules.PositionBarColliderHalfWidth + PhotoViewerRules.MinHandleClearance - 1e-5f,
                $"aspect {aspect}: right size handle collider left ({rightHandleColliderLeft}) overlapped move bar right ({PhotoViewerRules.PositionBarColliderHalfWidth})");
            Assert.True(handleHalfH >= PhotoViewerRules.MinHandleHalfHeight);
        }
    }

    [Fact]
    public void PreloadOwnershipPreventsStaleWaiterFromReleasingOrStealingNewerOwnersTexture()
    {
        var ownership = default(PhotoPreloadOwnership);

        // Generation 1 (A -> B) claims in-flight B.
        ownership.Claim(1);
        Assert.True(ownership.IsClaimed);
        Assert.True(ownership.IsOwnedBy(1));

        // Rapid B -> A -> B advances generation to 3 and reclaims the same in-flight B before waiter 1 wakes.
        ownership.Claim(3);
        Assert.False(ownership.IsOwnedBy(1));
        Assert.True(ownership.IsOwnedBy(3));

        // Stale waiter 1 wakes up, sees version mismatch, attempts to release: must NOT clear owner 3!
        Assert.False(ownership.ReleaseIfOwner(1));
        Assert.True(ownership.IsClaimed);
        Assert.True(ownership.IsOwnedBy(3));

        // Download finishes; waiter 3 validates ownership, releases, and consumes texture cleanly.
        Assert.True(ownership.IsOwnedBy(3));
        Assert.True(ownership.ReleaseIfOwner(3));
        Assert.False(ownership.IsClaimed);
    }

    [Fact]
    public void SwipeReleaseHandlesLastFrameThresholdCrossingsAndDragBackCancellation()
    {
        // Case 1: Armed during drag at 0.8 (not yet committed), release frame crosses commit threshold (1.1).
        Assert.Equal(1, PhotoViewerRules.ResolveSwipeReleaseDirection(
            armedDirection: 0,
            releaseCandidateDirection: 1,
            releaseDominantMag: 1.1f,
            releaseCommitReady: true,
            releaseReturnedToCenter: false));

        // Case 2: Committed during drag (+1), release frame dragged back to center (0.2) -> must cancel.
        Assert.Equal(0, PhotoViewerRules.ResolveSwipeReleaseDirection(
            armedDirection: 1,
            releaseCandidateDirection: 1,
            releaseDominantMag: 0.2f,
            releaseCommitReady: false,
            releaseReturnedToCenter: true));

        // Case 3: Committed during drag (-1), release frame pulled back below hysteresis (0.65) -> cancel.
        Assert.Equal(0, PhotoViewerRules.ResolveSwipeReleaseDirection(
            armedDirection: -1,
            releaseCandidateDirection: -1,
            releaseDominantMag: 0.65f,
            releaseCommitReady: false,
            releaseReturnedToCenter: false));

        // Case 4: Committed during drag (+1), release frame stays inside hysteresis band (0.85) -> commit.
        Assert.Equal(1, PhotoViewerRules.ResolveSwipeReleaseDirection(
            armedDirection: 1,
            releaseCandidateDirection: 1,
            releaseDominantMag: 0.85f,
            releaseCommitReady: false,
            releaseReturnedToCenter: false));

        // Case 5: Committed (+1), then reversed to (-1) at 0.80 without reaching reverse commit -> cancel.
        Assert.Equal(0, PhotoViewerRules.ResolveSwipeReleaseDirection(
            armedDirection: 1,
            releaseCandidateDirection: -1,
            releaseDominantMag: 0.80f,
            releaseCommitReady: false,
            releaseReturnedToCenter: false));
    }

    [Fact]
    public void PassthroughPhotoBrightnessIsStrictlyMonotonicAcrossFullSliderRange()
    {
        float[] samples = [0f, 0.2f, 0.4f, 0.6f, 0.8f, 1.0f];
        float prev = -1f;
        foreach (float s in samples)
        {
            float v = PhotoViewerRules.ComputePhotoPassthroughBaseBrightness(s, 0.4f);
            Assert.True(v > prev, $"brightness must strictly increase at slider={s}: {v} <= {prev}");
            Assert.InRange(v, 0.28f, 1.0f);
            prev = v;
        }
        Assert.Equal(1.0f, PhotoViewerRules.ComputePhotoPassthroughBaseBrightness(1.0f, 0.4f), 3);
    }

    [Fact]
    public void ZoomedScreenSwipeThresholdsStayScaleInvariantAcrossMagnification()
    {
        // Default 16:9 free screen at 1.15m distance (W=1.12m, H=0.63m): preserves tuned base ratios.
        PhotoViewerRules.ComputeEffectiveSwipeLocalThresholds(
            0.14f, 0.125f, 1.12f, 0.63f, 1.15f, out float defX, out float defY);
        Assert.Equal(0.14f, defX, 4);
        Assert.Equal(0.125f, defY, 4);

        // Smaller screen (W=0.56m, H=0.315m at 1.15m): preserves tuned base ratios.
        PhotoViewerRules.ComputeEffectiveSwipeLocalThresholds(
            0.14f, 0.125f, 0.56f, 0.315f, 1.15f, out float smallX, out float smallY);
        Assert.Equal(0.14f, smallX, 4);
        Assert.Equal(0.125f, smallY, 4);

        // Enlarged 3x and 5x free screens at 1.15m: world travel caps cleanly at angular limit (~0.184m H, ~0.144m V)
        // instead of scaling up 3x-5x and breaking wrist-flick page turns.
        PhotoViewerRules.ComputeEffectiveSwipeLocalThresholds(
            0.14f, 0.125f, 3.36f, 1.89f, 1.15f, out float zoom3X, out float zoom3Y);
        PhotoViewerRules.ComputeEffectiveSwipeLocalThresholds(
            0.14f, 0.125f, 5.60f, 3.15f, 1.15f, out float zoom5X, out float zoom5Y);
        Assert.Equal(1.15f * PhotoViewerRules.SwipeMaxAngularHorizTan, zoom3X * 3.36f, 4);
        Assert.Equal(1.15f * PhotoViewerRules.SwipeMaxAngularVertTan, zoom3Y * 1.89f, 4);
        Assert.Equal(zoom3X * 3.36f, zoom5X * 5.60f, 4);
        Assert.Equal(zoom3Y * 1.89f, zoom5Y * 3.15f, 4);
        Assert.True(zoom5X < zoom3X && zoom3X < defX);

        // Ultra-close screen honors minimum world floor so micro-jitter cannot false-trigger.
        PhotoViewerRules.ComputeEffectiveSwipeLocalThresholds(
            0.14f, 0.125f, 2.0f, 1.125f, 0.20f, out float closeX, out float closeY);
        Assert.Equal(PhotoViewerRules.SwipeMinWorldThresholdMeters, closeX * 2.0f, 4);
        Assert.Equal(PhotoViewerRules.SwipeMinWorldThresholdMeters, closeY * 1.125f, 4);

        // Invalid distance safely falls back to base ratios.
        PhotoViewerRules.ComputeEffectiveSwipeLocalThresholds(
            0.14f, 0.125f, 3.36f, 1.89f, float.NaN, out float fbX, out float fbY);
        Assert.Equal(0.14f, fbX, 4);
        Assert.Equal(0.125f, fbY, 4);
    }
}
