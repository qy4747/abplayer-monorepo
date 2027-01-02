using System;
using System.Collections.Generic;
using System.IO;
using ABPlayer;
using Xunit;

public sealed class PlaybackControlsRulesTests
{
    // -------------------------------------------------------------------------
    // 1. Temporary Hold-Speed State Machine
    // -------------------------------------------------------------------------

    [Fact]
    public void HoldSpeed_ActivatesAfterDelayAndRestoresExactPriorSpeed()
    {
        var sm = new HoldSpeedStateMachine(2.0f);
        Assert.Equal(2.0f, sm.BoostSpeed);

        // Press start (t = 0)
        var t0 = sm.Update(holdPressed: true, dtSec: 0.016f, canBoost: true, currentSpeed: 1.25f, activationDelaySec: 0.32f);
        Assert.Equal(HoldSpeedTransitionKind.None, t0.Kind);
        Assert.False(sm.IsActive);

        // Still under delay
        var t1 = sm.Update(true, 0.20f, true, 1.25f, 0.32f);
        Assert.Equal(HoldSpeedTransitionKind.None, t1.Kind);
        Assert.False(sm.IsActive);

        // Crosses delay -> activates 2.0x and saves 1.25x
        var t2 = sm.Update(true, 0.15f, true, 1.25f, 0.32f);
        Assert.Equal(HoldSpeedTransitionKind.Activated, t2.Kind);
        Assert.Equal(2.0f, t2.TargetSpeed, 3);
        Assert.Equal(1.25f, t2.PriorSpeed, 3);
        Assert.True(sm.IsActive);

        // Release -> restores exact 1.25x
        var t3 = sm.Update(false, 0.016f, true, 2.0f, 0.32f);
        Assert.Equal(HoldSpeedTransitionKind.Restored, t3.Kind);
        Assert.Equal(1.25f, t3.TargetSpeed, 3);
        Assert.False(sm.IsActive);
    }

    [Fact]
    public void HoldSpeed_QuickTapEmitsTapReleasedWithoutActivatingBoost()
    {
        var sm = new HoldSpeedStateMachine(2.0f);
        sm.Update(true, 0.016f, true, 1.0f, 0.32f);
        sm.Update(true, 0.10f, true, 1.0f, 0.32f);
        var rel = sm.Update(false, 0.016f, true, 1.0f, 0.32f);
        Assert.Equal(HoldSpeedTransitionKind.TapReleased, rel.Kind);
        Assert.False(sm.IsActive);
    }

    [Fact]
    public void HoldSpeed_BoostTierNormalizationAndLiveUpdateWhileActive()
    {
        Assert.Equal(1.5f, HoldSpeedStateMachine.NormalizeBoostSpeed(1.2f));
        Assert.Equal(2.0f, HoldSpeedStateMachine.NormalizeBoostSpeed(2.1f));
        Assert.Equal(3.0f, HoldSpeedStateMachine.NormalizeBoostSpeed(5.0f));
        Assert.Equal(2.0f, HoldSpeedStateMachine.NormalizeBoostSpeed(float.NaN));

        var sm = new HoldSpeedStateMachine(1.5f);
        sm.Update(true, 0.016f, true, 0.75f, 0.12f);
        var act = sm.Update(true, 0.15f, true, 0.75f, 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.Activated, act.Kind);
        Assert.Equal(1.5f, act.TargetSpeed, 3);

        // Live tier upgrade to 3.0x while holding
        var live = sm.SetBoostSpeed(3.0f);
        Assert.Equal(HoldSpeedTransitionKind.BoostSpeedUpdated, live.Kind);
        Assert.Equal(3.0f, live.TargetSpeed, 3);

        // Releasing still restores original 0.75x
        var rel = sm.Update(false, 0.016f, true, 3.0f, 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.Restored, rel.Kind);
        Assert.Equal(0.75f, rel.TargetSpeed, 3);
    }

    [Fact]
    public void HoldSpeed_CancelsCleanlyOnPauseVideoSwitchOrHandLockAndRequiresRelease()
    {
        var sm = new HoldSpeedStateMachine(2.0f);
        sm.Update(true, 0.016f, true, 1.5f, 0.12f);
        var act = sm.Update(true, 0.15f, true, 1.5f, 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.Activated, act.Kind);

        // Pause / hand-lock flips canBoost = false while button still held
        var cancelled = sm.Update(true, 0.016f, canBoost: false, currentSpeed: 2.0f, activationDelaySec: 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.Restored, cancelled.Kind);
        Assert.Equal(1.5f, cancelled.TargetSpeed, 3);
        Assert.True(sm.WaitForRelease);

        // Even if canBoost returns true while still held, must wait for physical release
        var ignored = sm.Update(true, 0.50f, canBoost: true, currentSpeed: 1.5f, activationDelaySec: 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.None, ignored.Kind);
        Assert.False(sm.IsActive);

        // Release clears waitForRelease without firing TapReleased
        var rel = sm.Update(false, 0.016f, canBoost: true, currentSpeed: 1.5f, activationDelaySec: 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.None, rel.Kind);
        Assert.False(sm.WaitForRelease);

        // Explicit Cancel on video switch while active
        sm.Update(true, 0.016f, true, 1.25f, 0.12f);
        sm.Update(true, 0.15f, true, 1.25f, 0.12f);
        Assert.True(sm.Cancel(requireRelease: true, out float restore));
        Assert.Equal(1.25f, restore, 3);
        Assert.False(sm.IsActive);
        Assert.True(sm.WaitForRelease);
    }

    // -------------------------------------------------------------------------
    // 2. Thumbstick Pre-Select Seek State Machine
    // -------------------------------------------------------------------------

    [Fact]
    public void PreSelectSeek_AccumulatesDuringHoldAndCommitsSingleSeekOnCenter()
    {
        var sm = new ThumbstickPreSelectSeekMachine();
        long dur = 3_600_000L; // 60 min
        long pos = 120_000L;   // 2:00
        int commitCount = 0;
        long committedTarget = -1L;

        // First push right -> +10s immediately, NO commit yet
        var e0 = sm.Update(0.95f, 0f, 0.016f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.Started, e0.Kind);
        Assert.Equal(130_000L, e0.TargetMs);
        Assert.Equal(10_000L, e0.DeltaMs);

        // Hold right past initial delay + two repeat intervals (full throw -> +30s per repeat)
        for (int i = 0; i < 45; i++)
        {
            var e = sm.Update(0.95f, 0f, 0.016f, true, pos, dur);
            Assert.NotEqual(ThumbstickPreSelectEventKind.Committed, e.Kind);
        }
        Assert.True(sm.IsActive);
        long expectedTarget = sm.TargetMs;
        Assert.True(expectedTarget >= 190_000L);

        // Return to center -> enters PendingCommit, NOT committed on first centered frame
        var centered0 = sm.Update(0f, 0f, 0.02f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.None, centered0.Kind);
        Assert.True(sm.IsPendingCommit);

        // After CommitSettleSec elapses -> emits ONE single Committed event
        for (int i = 0; i < 10; i++)
        {
            var e = sm.Update(0f, 0f, 0.02f, true, pos, dur);
            if (e.Kind == ThumbstickPreSelectEventKind.Committed)
            {
                commitCount++;
                committedTarget = e.TargetMs;
            }
        }
        Assert.Equal(1, commitCount);
        Assert.Equal(expectedTarget, committedTarget);
        Assert.False(sm.IsActive);
    }

    [Fact]
    public void PreSelectSeek_RapidMultiTapAccumulatesIntoSingleCommit()
    {
        var sm = new ThumbstickPreSelectSeekMachine();
        long dur = 600_000L;
        long pos = 100_000L;

        // Tap 1 right (+10s)
        Assert.Equal(ThumbstickPreSelectEventKind.Started, sm.Update(0.8f, 0f, 0.016f, true, pos, dur).Kind);
        // Center briefly (40ms < 120ms settle)
        Assert.Equal(ThumbstickPreSelectEventKind.None, sm.Update(0f, 0f, 0.04f, true, pos, dur).Kind);
        // Tap 2 right (+20s)
        var tap2 = sm.Update(0.8f, 0f, 0.016f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.Updated, tap2.Kind);
        Assert.Equal(120_000L, tap2.TargetMs);
        // Center briefly
        sm.Update(0f, 0f, 0.04f, true, pos, dur);
        // Tap 3 right (+30s)
        var tap3 = sm.Update(0.8f, 0f, 0.016f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.Updated, tap3.Kind);
        Assert.Equal(130_000L, tap3.TargetMs);

        // Settle at center -> commits ONCE at 130_000
        sm.Update(0f, 0f, 0.02f, true, pos, dur);
        var commit = sm.Update(0f, 0f, 0.15f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.Committed, commit.Kind);
        Assert.Equal(130_000L, commit.TargetMs);
    }

    [Fact]
    public void PreSelectSeek_OppositeFlickThroughCenterCancelsWithoutSeeking()
    {
        var sm = new ThumbstickPreSelectSeekMachine();
        long dur = 600_000L;
        long pos = 120_000L;

        Assert.Equal(ThumbstickPreSelectEventKind.Started, sm.Update(0.85f, 0f, 0.016f, true, pos, dur).Kind);
        Assert.Equal(130_000L, sm.TargetMs);

        // Stick crosses center for 2 frames (~32ms) on the way to opposite flick
        Assert.Equal(ThumbstickPreSelectEventKind.None, sm.Update(0.1f, 0f, 0.016f, true, pos, dur).Kind);
        Assert.Equal(ThumbstickPreSelectEventKind.None, sm.Update(-0.1f, 0f, 0.016f, true, pos, dur).Kind);

        // Opposite flick reaches -0.7 -> cancels cleanly without committing!
        var cancel = sm.Update(-0.70f, 0f, 0.016f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.Cancelled, cancel.Kind);
        Assert.False(sm.IsActive);
        Assert.True(sm.WaitForCenter);

        // Continuing to hold left does NOT start a new seek until centered
        Assert.Equal(ThumbstickPreSelectEventKind.None, sm.Update(-0.85f, 0f, 0.05f, true, pos, dur).Kind);
        Assert.False(sm.IsActive);

        // Return to center clears WaitForCenter
        sm.Update(0f, 0f, 0.016f, true, pos, dur);
        Assert.False(sm.WaitForCenter);
    }

    [Fact]
    public void PreSelectSeek_ExplicitCancelAndPartialSeekCapClamping()
    {
        var sm = new ThumbstickPreSelectSeekMachine();
        long dur = 600_000L;
        long pos = 100_000L;
        long cap = 105_000L;

        var start = sm.Update(0.85f, 0f, 0.016f, true, pos, dur, maxSeekableMs: cap);
        Assert.Equal(ThumbstickPreSelectEventKind.Started, start.Kind);
        Assert.Equal(cap, start.TargetMs);
        Assert.True(start.HitSeekCap);

        // Explicit B-button / hand-lock cancel
        var cancel = sm.Cancel(requireCenter: true);
        Assert.Equal(ThumbstickPreSelectEventKind.Cancelled, cancel.Kind);
        Assert.False(sm.IsActive);

        // Pushing left from 0ms has 0 delta -> settles as Cancelled rather than redundant SeekTo(0)
        sm.Reset();
        var atZero = sm.Update(-0.8f, 0f, 0.016f, true, 0L, dur);
        Assert.Equal(0L, atZero.TargetMs);
        sm.Update(0f, 0f, 0.016f, true, 0L, dur);
        var settled = sm.Update(0f, 0f, 0.20f, true, 0L, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.Cancelled, settled.Kind);
    }

    [Fact]
    public void SeekPreviewChapterProviderDelegate_SuppliesChapterMetadata()
    {
        SeekPreviewChapterProvider provider = (string mediaKey, long targetMs, out SeekPreviewChapterInfo chapter) =>
        {
            if (mediaKey == "emby:ep1" && targetMs >= 90_000L && targetMs < 600_000L)
            {
                chapter = new SeekPreviewChapterInfo("第 1 章：序幕", 90_000L, 600_000L, chapterIndex: 1, thumbnailKey: "tile:1");
                return true;
            }
            chapter = default;
            return false;
        };

        Assert.True(provider("emby:ep1", 125_000L, out var ch));
        Assert.True(ch.HasTitle);
        Assert.Equal("第 1 章：序幕", ch.Title);
        Assert.Equal(90_000L, ch.ChapterStartMs);
        Assert.Equal(600_000L, ch.ChapterEndMs);
        Assert.Equal(1, ch.ChapterIndex);
        Assert.False(provider("emby:ep1", 10_000L, out _));
    }

    // -------------------------------------------------------------------------
    // 3. Viewing Hand / Input Lock (Session-Only)
    // -------------------------------------------------------------------------

    [Fact]
    public void ViewingInputLock_BlocksInputAndRequiresDeliberateHoldOrExplicitUnlock()
    {
        var lk = new ViewingInputLockStateMachine(unlockHoldThresholdSeconds: 0.90f);
        Assert.False(lk.IsLocked);
        Assert.False(lk.ShouldSuppressPlaybackInput());

        Assert.True(lk.Lock());
        Assert.True(lk.IsLocked);
        Assert.True(lk.ShouldSuppressPlaybackInput());

        // Partial hold (0.45s) followed by release resets progress and stays locked
        Assert.False(lk.UpdateUnlockHold(true, 0.45f));
        Assert.InRange(lk.UnlockProgress01, 0.49f, 0.51f);
        Assert.False(lk.UpdateUnlockHold(false, 0.016f));
        Assert.Equal(0f, lk.UnlockProgress01);
        Assert.True(lk.IsLocked);

        // Blocked hint cooldown
        Assert.True(lk.ShouldShowBlockedHint(10.0, cooldownSec: 2.0));
        Assert.False(lk.ShouldShowBlockedHint(11.0, cooldownSec: 2.0));
        Assert.True(lk.ShouldShowBlockedHint(12.1, cooldownSec: 2.0));

        // Full continuous hold >= 0.90s unlocks
        Assert.False(lk.UpdateUnlockHold(true, 0.50f));
        Assert.True(lk.UpdateUnlockHold(true, 0.45f));
        Assert.False(lk.IsLocked);
        Assert.Equal(0f, lk.UnlockProgress01);

        // Leaving playback always resets lock
        lk.Lock();
        Assert.True(lk.ResetOnLeavePlayback());
        Assert.False(lk.IsLocked);
    }

    // -------------------------------------------------------------------------
    // 4. A-B Loop State Machine
    // -------------------------------------------------------------------------

    [Fact]
    public void AbLoop_AutoSwapsWhenBLessThanAAndEnforcesMinSpan()
    {
        var loop = new AbLoopStateMachine();
        Assert.True(loop.SetPointA(60_000L, 120_000L));
        Assert.False(loop.Enabled);

        // B < A -> auto-swaps to [20_000, 60_000] and enables
        Assert.True(loop.SetPointB(20_000L, 120_000L));
        Assert.True(loop.Enabled);
        Assert.Equal(20_000L, loop.StartMs);
        Assert.Equal(60_000L, loop.EndMs);

        // Same timestamp -> enforces >= 1000ms span
        loop.Clear();
        loop.SetPointA(50_000L, 120_000L);
        loop.SetPointB(50_200L, 120_000L);
        Assert.True(loop.IsValidRange);
        Assert.Equal(50_000L, loop.StartMs);
        Assert.Equal(51_000L, loop.EndMs);

        // Near end of clip -> shifts A backwards to preserve 1000ms span inside duration
        loop.Clear();
        loop.SetPointA(119_800L, 120_000L);
        loop.SetPointB(120_000L, 120_000L);
        Assert.Equal(119_000L, loop.StartMs);
        Assert.Equal(120_000L, loop.EndMs);

        // Clip shorter than 1000ms cannot enable
        loop.Clear();
        Assert.False(loop.SetRange(0L, 800L, 800L));
        Assert.False(loop.Enabled);
    }

    [Fact]
    public void AbLoop_SeekGuardsPreventInfiniteLoopAndRespectPauseAndManualSeekOutside()
    {
        var loop = new AbLoopStateMachine();
        Assert.True(loop.SetRange(10_000L, 20_000L, 120_000L, enable: true));

        // Paused at B -> does NOT loop
        Assert.False(loop.Evaluate(20_100L, isPlaying: false, nowSec: 1.0, out _));

        // Playing at B -> triggers jump to A
        Assert.True(loop.Evaluate(20_050L, isPlaying: true, nowSec: 1.0, out long target1));
        Assert.Equal(10_000L, target1);

        // Subsequent stale decoder frames still at >= B right after jump -> blocked by guard!
        Assert.False(loop.Evaluate(20_080L, isPlaying: true, nowSec: 1.1, out _));
        Assert.False(loop.Evaluate(20_100L, isPlaying: true, nowSec: 1.8, out _));

        // Decoder arrives back at A (10.2s) -> guard clears, reaches B again at t=11.0 -> loops again!
        Assert.False(loop.Evaluate(10_200L, isPlaying: true, nowSec: 1.9, out _));
        Assert.True(loop.Evaluate(20_000L, isPlaying: true, nowSec: 11.0, out long target2));
        Assert.Equal(10_000L, target2);

        // User manually seeks past B (e.g., 45s) -> loop suppresses itself so playback isn't yanked back
        loop.NotifyManualSeek(45_000L);
        Assert.True(loop.IsSuppressedByManualSeekOutside);
        Assert.False(loop.Evaluate(45_500L, isPlaying: true, nowSec: 15.0, out _));

        // User manually seeks back inside [A, B] -> settles at 15s, then re-arms cleanly
        loop.NotifyManualSeek(15_000L);
        Assert.False(loop.IsSuppressedByManualSeekOutside);
        Assert.False(loop.Evaluate(15_000L, isPlaying: true, nowSec: 16.0, out _));
        Assert.True(loop.Evaluate(20_100L, isPlaying: true, nowSec: 20.0, out long target3));
        Assert.Equal(10_000L, target3);
    }

    // -------------------------------------------------------------------------
    // 5. Timestamp Bookmarks
    // -------------------------------------------------------------------------

    [Fact]
    public void Bookmarks_SortedDeduplicatedWithin2sAndCappedAt32()
    {
        var list = new List<TimestampBookmark>();
        long dur = 3_600_000L;

        // Add unsorted
        list = TimestampBookmarkRules.AddOrUpdate(list, 90_000L, dur, "高能片段", 1000L, out _, out bool rep1);
        Assert.False(rep1);
        list = TimestampBookmarkRules.AddOrUpdate(list, 30_000L, dur, "开场", 1001L, out _, out bool rep2);
        Assert.False(rep2);
        Assert.Equal(2, list.Count);
        Assert.Equal(30_000L, list[0].PositionMs);
        Assert.Equal(90_000L, list[1].PositionMs);

        // Dedupe within 2000ms (91.5s updates 90.0s in place)
        list = TimestampBookmarkRules.AddOrUpdate(list, 91_500L, dur, "更新的高能", 1002L, out var updated, out bool rep3);
        Assert.True(rep3);
        Assert.Equal(2, list.Count);
        Assert.Equal(91_500L, updated.PositionMs);
        Assert.Equal("更新的高能", list[1].Label);

        // Enforce cap of 32 per video (evicts oldest CreatedAtUnixMs)
        var capped = new List<TimestampBookmark>();
        for (int i = 0; i < 40; i++)
        {
            long pos = (i + 1) * 10_000L;
            capped = TimestampBookmarkRules.AddOrUpdate(capped, pos, dur, $"点{i}", 2000L + i, out _, out _);
        }
        Assert.Equal(TimestampBookmarkRules.MaxBookmarksPerVideo, capped.Count);
        // Oldest 8 (i = 0..7 -> pos 10s..80s) evicted; earliest remaining is 90s
        Assert.Equal(90_000L, capped[0].PositionMs);
        Assert.Equal(400_000L, capped[capped.Count - 1].PositionMs);

        // Navigation helpers & formatting
        Assert.Equal(100_000L, TimestampBookmarkRules.FindNext(capped, 90_000L).PositionMs);
        Assert.Equal(90_000L, TimestampBookmarkRules.FindPrevious(capped, 100_000L).PositionMs);
        Assert.Equal("01:30", TimestampBookmarkRules.FormatTimestampMs(90_000L));
        Assert.Equal("1:05:09", TimestampBookmarkRules.FormatTimestampMs(3_909_000L));
    }

    // -------------------------------------------------------------------------
    // 6. Folder / Series Skip Intro & Outro
    // -------------------------------------------------------------------------

    [Fact]
    public void SkipIntroOutro_TriggersOnceOnFreshStartNotAfterManualSeekBackAndGuardsShortClips()
    {
        var cfg = new SkipIntroOutroConfig(introSeconds: 90, outroSeconds: 60);
        var sm = new SkipIntroOutroStateMachine();

        // Short clip guard: duration = 90 + 60 + 30 = 180s -> NOT strictly greater than intro+outro+30s!
        sm.BeginItem(isFreshStart: true, initialPositionMs: 0L, durationMs: 180_000L, config: cfg);
        Assert.Equal(SkipActionKind.None, sm.Evaluate(1_000L, 180_000L, true, true, false, cfg).Kind);
        Assert.Equal(SkipActionKind.None, sm.Evaluate(125_000L, 180_000L, true, true, false, cfg).Kind);

        // Long episode (24 min = 1,440,000ms) fresh start -> triggers SkipIntro once
        long dur = 1_440_000L;
        sm.BeginItem(isFreshStart: true, initialPositionMs: 500L, durationMs: dur, config: cfg);
        var introEval = sm.Evaluate(1_200L, dur, isPlaying: true, canSeek: true, isLive: false, config: cfg);
        Assert.Equal(SkipActionKind.SkipIntro, introEval.Kind);
        Assert.Equal(90_000L, introEval.TargetMs);

        // User manually seeks BACK into the intro (15s) -> MUST NOT skip intro again!
        sm.NotifyManualSeek(15_000L, dur, cfg);
        var afterRewind = sm.Evaluate(15_500L, dur, isPlaying: true, canSeek: true, isLive: false, config: cfg);
        Assert.Equal(SkipActionKind.None, afterRewind.Kind);

        // Mid-episode normal playback -> None
        Assert.Equal(SkipActionKind.None, sm.Evaluate(700_000L, dur, true, true, false, cfg).Kind);

        // Enter outro [1_380_000, 1_440_000] -> triggers SkipOutro ONCE
        var outroEval = sm.Evaluate(1_380_500L, dur, true, true, false, cfg);
        Assert.Equal(SkipActionKind.SkipOutro, outroEval.Kind);
        Assert.Equal(1_380_000L, outroEval.TargetMs);
        Assert.Equal(SkipActionKind.None, sm.Evaluate(1_382_000L, dur, true, true, false, cfg).Kind);

        // Resumed episode mid-way -> does NOT skip intro even if later rewound
        sm.BeginItem(isFreshStart: false, initialPositionMs: 300_000L, durationMs: dur, config: cfg);
        Assert.Equal(SkipActionKind.None, sm.Evaluate(5_000L, dur, true, true, false, cfg).Kind);

        // Yields to active A-B loop
        sm.BeginItem(isFreshStart: true, initialPositionMs: 0L, durationMs: dur, config: cfg);
        Assert.Equal(SkipActionKind.None, sm.Evaluate(1_000L, dur, true, true, false, cfg, abLoopActive: true).Kind);
    }

    [Fact]
    public void FolderSeriesKey_ExtractsPriorityKeysAndStripsUrlSecrets()
    {
        // Emby series takes top priority across different episodes in same series
        string embyEp1 = FolderSeriesKeyRules.ResolveKey("emby", "srv-1", "SERIES_42", 0L, 0, "emby:srv-1:ep1", "emby://srv-1/ep1", "");
        string embyEp2 = FolderSeriesKeyRules.ResolveKey("emby", "srv-1", "SERIES_42", 0L, 0, "emby:srv-1:ep2", "emby://srv-1/ep2", "");
        Assert.Equal("emby-series:srv-1:series_42", embyEp1);
        Assert.Equal(embyEp1, embyEp2);

        // Local/WebDAV files in same folder share identical normalized folder key, with secrets/tokens stripped
        string webdavEp1 = FolderSeriesKeyRules.ResolveKey("webdav", "", "", 0L, 0, "",
            "https://user:supersecret@nas.local:8443/Anime/ShowA/ep01.mkv?token=SECRET_TOKEN_1", "");
        string webdavEp2 = FolderSeriesKeyRules.ResolveKey("webdav", "", "", 0L, 0, "",
            "https://otheruser:otherpass@nas.local:8443/Anime/ShowA/ep02.mkv?token=SECRET_TOKEN_2", "");
        Assert.Equal(webdavEp1, webdavEp2);
        Assert.StartsWith("folder:", webdavEp1);
        Assert.DoesNotContain("supersecret", webdavEp1, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET_TOKEN", webdavEp1, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nas.local", webdavEp1, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 7. Extensible Per-Video Settings & Bounded LRU JSON Round-Trip
    // -------------------------------------------------------------------------

    [Fact]
    public void PerVideoSettings_JsonRoundTripsAllPhase1AndWave1BFieldsWithoutLeakingUrls()
    {
        var doc = new PerVideoSettingsDocument();
        string rawUrlWithSecret = "https://secretuser:pass123@media.example.com/private/movie.mp4?api_key=TOPSECRET99";

        Assert.True(PerVideoSettingsRules.UpsertVideo(doc, rawUrlWithSecret, rec =>
        {
            rec.StereoModeOverride = 2;
            rec.Vr180VerticalOffset = -0.125f;
            rec.DepthStrength = 0.78f;
            rec.SubtitleOffsetMs = -450;
            rec.SecondarySubtitleOffsetMs = 300;
            rec.ChromaKeyMode = 1;
            rec.AbLoopStartMs = 45_000L;
            rec.AbLoopEndMs = 95_000L;
            rec.PlaybackSpeed = 1.5f;
            rec.Bookmarks.Add(new TimestampBookmark(12_000L, "开场 \"高能\" \\ 测试", 1_700_000_001L));
            rec.Bookmarks.Add(new TimestampBookmark(88_000L, "结尾彩蛋", 1_700_000_002L));
        }, nowUnixMs: 1_700_000_100L));

        Assert.True(PerVideoSettingsRules.UpsertSeriesSkip(doc, "emby-series:srv1:show9", 85, 70, nowUnixMs: 1_700_000_200L));

        string json = PerVideoSettingsRules.SerializeJson(doc);
        Assert.DoesNotContain("TOPSECRET99", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pass123", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("media.example.com", json, StringComparison.OrdinalIgnoreCase);

        var restored = PerVideoSettingsRules.DeserializeJson(json);
        Assert.True(PerVideoSettingsRules.TryGetVideo(restored, rawUrlWithSecret, out var recOut));
        Assert.Equal(2, recOut.StereoModeOverride);
        Assert.Equal(-0.125f, recOut.Vr180VerticalOffset.Value, 4);
        Assert.Equal(0.78f, recOut.DepthStrength.Value, 4);
        Assert.Equal(-450, recOut.SubtitleOffsetMs);
        Assert.Equal(300, recOut.SecondarySubtitleOffsetMs);
        Assert.Equal(1, recOut.ChromaKeyMode);
        Assert.Equal(45_000L, recOut.AbLoopStartMs);
        Assert.Equal(95_000L, recOut.AbLoopEndMs);
        Assert.Equal(1.5f, recOut.PlaybackSpeed.Value, 3);
        Assert.Equal(1_700_000_100L, recOut.LastUpdatedUnixMs);
        Assert.Equal(2, recOut.Bookmarks.Count);
        Assert.Equal("开场 \"高能\" \\ 测试", recOut.Bookmarks[0].Label);
        Assert.Equal(88_000L, recOut.Bookmarks[1].PositionMs);

        Assert.True(PerVideoSettingsRules.TryGetSeriesSkip(restored, "emby-series:srv1:show9", out var skipOut));
        Assert.Equal(85, skipOut.IntroSeconds);
        Assert.Equal(70, skipOut.OutroSeconds);
    }

    [Fact]
    public void PerVideoSettings_EnforcesLruBoundAndPreservesTouchedEntries()
    {
        var doc = new PerVideoSettingsDocument();
        for (int i = 0; i < 505; i++)
        {
            PerVideoSettingsRules.UpsertVideo(doc, $"video:{i}", rec => rec.PlaybackSpeed = 1.25f, nowUnixMs: 1000L + i);
            // Touch video:0 at i == 400 so it stays hot in LRU
            if (i == 400)
                Assert.True(PerVideoSettingsRules.TryGetVideo(doc, "video:0", out _, nowUnixMs: 5000L, touchLru: true));
        }

        Assert.Equal(PerVideoSettingsRules.DefaultMaxVideoEntries, doc.Videos.Count);
        // video:0 was touched at t=5000 -> MUST survive!
        Assert.True(PerVideoSettingsRules.TryGetVideo(doc, "video:0", out _));
        // video:1..video:5 were oldest (t=1001..1005) -> MUST be evicted!
        Assert.False(PerVideoSettingsRules.TryGetVideo(doc, "video:1", out _));
        Assert.False(PerVideoSettingsRules.TryGetVideo(doc, "video:5", out _));
        // video:6 and video:504 -> survive!
        Assert.True(PerVideoSettingsRules.TryGetVideo(doc, "video:6", out _));
        Assert.True(PerVideoSettingsRules.TryGetVideo(doc, "video:504", out _));
    }

    [Fact]
    public void PerVideoSettings_HandlesCorruptJsonAndEmptyRecordCleanup()
    {
        var bad1 = PerVideoSettingsRules.DeserializeJson("{not valid json");
        Assert.Empty(bad1.Videos);
        Assert.Empty(bad1.SeriesSkip);

        var bad2 = PerVideoSettingsRules.DeserializeJson("[]");
        Assert.Empty(bad2.Videos);

        var doc = new PerVideoSettingsDocument();
        PerVideoSettingsRules.UpsertVideo(doc, "v:clean", rec => rec.PlaybackSpeed = 1.5f, nowUnixMs: 10L);
        Assert.Single(doc.Videos);
        // Resetting speed back to default 1.0x leaves record empty -> auto-pruned
        PerVideoSettingsRules.UpsertVideo(doc, "v:clean", rec => rec.PlaybackSpeed = 1.0f, nowUnixMs: 20L);
        Assert.Empty(doc.Videos);
    }

    [Fact]
    public void AbLoop_PlaybackEndedLoopsWhenEndMatchesDurationAndRespectsSuppression()
    {
        var loop = new AbLoopStateMachine();
        Assert.True(loop.SetRange(100_000L, 120_000L, 120_000L, enable: true));
        Assert.True(loop.EvaluateOnPlaybackEnded(120_000L, out long target));
        Assert.Equal(100_000L, target);

        // When manually sought outside [A, B], end-of-clip does not hijack playback
        loop.NotifyManualSeek(10_000L);
        Assert.False(loop.EvaluateOnPlaybackEnded(120_000L, out _));
    }

    [Fact]
    public void SkipIntroOutro_ManualSeekIntoOutroSuppressesOutroSkip()
    {
        var cfg = new SkipIntroOutroConfig(introSeconds: 60, outroSeconds: 90);
        var sm = new SkipIntroOutroStateMachine();
        long dur = 1_200_000L; // 20 min
        sm.BeginItem(isFreshStart: false, initialPositionMs: 300_000L, durationMs: dur, config: cfg);

        // User intentionally scrubs into credits at 19:00 -> must not insta-skip
        sm.NotifyManualSeek(1_140_000L, dur, cfg);
        Assert.Equal(SkipActionKind.None, sm.Evaluate(1_145_000L, dur, true, true, false, cfg).Kind);
    }

    [Fact]
    public void EmbyPageMigration_UsesOnlyMatchingEpisodeAndNeverReplacesCurrentSettings()
    {
        const string item = "emby|emby:srv1:item42";
        var doc = new PerVideoSettingsDocument();
        PerVideoSettingsRules.UpsertVideo(doc, item + ":p:3", v => v.SubtitleOffsetMs = 750, 120);
        Assert.False(PerVideoSettingsRules.AdoptEmbyPage(doc, "emby|emby:srv2:item42", 3));
        Assert.False(PerVideoSettingsRules.AdoptEmbyPage(doc, item, 2));
        Assert.True(PerVideoSettingsRules.AdoptEmbyPage(doc, item, 3));
        Assert.False(PerVideoSettingsRules.TryGetVideo(doc, item + ":p:3", out _));
        PerVideoSettingsRules.UpsertVideo(doc, item + ":p:4", v => v.SubtitleOffsetMs = 250, 130);
        Assert.False(PerVideoSettingsRules.AdoptEmbyPage(doc, item, 4));
        string json = PerVideoSettingsRules.SerializeJson(doc);
        Assert.DoesNotContain("item42", json);
        Assert.True(PerVideoSettingsRules.TryDeserializeJson(json, out var restored));
        Assert.True(PerVideoSettingsRules.TryGetVideo(restored, item, out var saved));
        Assert.Equal(750, saved.SubtitleOffsetMs);
    }

    [Fact]
    public void PerVideoSettings_MediaKeyNormalizationIsIdempotentAndSeriesLruEvictsOldest()
    {
        string raw = "emby:srv1:item42";
        string norm1 = PerVideoSettingsRules.NormalizeMediaKey(raw);
        string norm2 = PerVideoSettingsRules.NormalizeMediaKey(norm1);
        Assert.Equal(norm1, norm2);
        Assert.StartsWith("m:", norm1);
        Assert.Equal(26, norm1.Length);

        var doc = new PerVideoSettingsDocument();
        for (int i = 0; i < 6; i++)
            PerVideoSettingsRules.UpsertSeriesSkip(doc, $"emby-series:s:{i}", 60, 30, nowUnixMs: 100L + i, maxEntries: 4);

        Assert.Equal(4, doc.SeriesSkip.Count);
        Assert.False(PerVideoSettingsRules.TryGetSeriesSkip(doc, "emby-series:s:0", out _));
        Assert.False(PerVideoSettingsRules.TryGetSeriesSkip(doc, "emby-series:s:1", out _));
        Assert.True(PerVideoSettingsRules.TryGetSeriesSkip(doc, "emby-series:s:2", out _));
        Assert.True(PerVideoSettingsRules.TryGetSeriesSkip(doc, "emby-series:s:5", out _));
    }

    // -------------------------------------------------------------------------
    // 8. Codex Review Regression Tests (P1-01..P1-09 & P2-01..P2-05)
    // -------------------------------------------------------------------------

    [Fact]
    public void HoldSpeed_PauseOrSwitchRequireReleaseBlocksReactivationUntilPhysicalRelease()
    {
        var sm = new HoldSpeedStateMachine(2.0f);
        sm.Update(true, 0.016f, true, 1.25f, 0.12f);
        var act = sm.Update(true, 0.15f, true, 1.25f, 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.Activated, act.Kind);

        // Video switch / pause calls Cancel(requireRelease: true)
        Assert.True(sm.Cancel(requireRelease: true, out float restore));
        Assert.Equal(1.25f, restore, 3);
        Assert.True(sm.WaitForRelease);

        // Calling Cancel(requireRelease: true) a second time while still held keeps WaitForRelease = true
        Assert.False(sm.Cancel(requireRelease: true, out _));
        Assert.True(sm.WaitForRelease);

        // Keeping button held after resume/new video MUST NOT re-activate boost
        var stillHeld = sm.Update(true, 1.0f, true, 1.0f, 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.None, stillHeld.Kind);
        Assert.False(sm.IsActive);

        // Physical release unlocks WaitForRelease without emitting TapReleased
        var released = sm.Update(false, 0.016f, true, 1.0f, 0.12f);
        Assert.Equal(HoldSpeedTransitionKind.None, released.Kind);
        Assert.False(sm.WaitForRelease);
    }

    [Fact]
    public void PreSelectSeek_RollingFromRightToUpNeverCommitsAndCancelsCleanly()
    {
        var sm = new ThumbstickPreSelectSeekMachine();
        long dur = 600_000L;
        long pos = 120_000L;

        Assert.Equal(ThumbstickPreSelectEventKind.Started, sm.Update(0.90f, 0f, 0.016f, true, pos, dur).Kind);
        Assert.Equal(130_000L, sm.TargetMs);

        // Roll stick diagonally to upper-right then straight up (0, 1.0)
        Assert.Equal(ThumbstickPreSelectEventKind.None, sm.Update(0.25f, 0.40f, 0.05f, true, pos, dur).Kind);
        Assert.False(sm.IsPendingCommit);

        var rolledUp = sm.Update(0f, 0.95f, 0.05f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.Cancelled, rolledUp.Kind);
        Assert.False(sm.IsActive);
        Assert.True(sm.WaitForCenter);

        // Even if entering PendingCommit first, pushing Y during settle cancels/prevents commit
        sm.Reset();
        Assert.Equal(ThumbstickPreSelectEventKind.Started, sm.Update(0.85f, 0f, 0.016f, true, pos, dur).Kind);
        Assert.Equal(ThumbstickPreSelectEventKind.None, sm.Update(0f, 0f, 0.05f, true, pos, dur).Kind);
        Assert.True(sm.IsPendingCommit);
        var nudgedY = sm.Update(0f, 0.40f, 0.15f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.None, nudgedY.Kind);
        Assert.True(sm.IsPendingCommit); // did NOT commit because Y was not centered!
        var pushedUp = sm.Update(0f, 0.80f, 0.05f, true, pos, dur);
        Assert.Equal(ThumbstickPreSelectEventKind.Cancelled, pushedUp.Kind);
        Assert.False(sm.IsActive);
    }

    [Fact]
    public void PreSelectSeek_CancelTrueFollowedByCancelFalseClearsWaitForCenter()
    {
        var sm = new ThumbstickPreSelectSeekMachine();
        long dur = 600_000L;

        Assert.Equal(ThumbstickPreSelectEventKind.Started, sm.Update(0.85f, 0f, 0.016f, true, 100_000L, dur).Kind);
        Assert.Equal(ThumbstickPreSelectEventKind.Cancelled, sm.Cancel(requireCenter: true).Kind);
        Assert.True(sm.WaitForCenter);

        // Leaving video playback calls Cancel(false) even from Idle -> MUST clear WaitForCenter!
        sm.Cancel(requireCenter: false);
        Assert.False(sm.WaitForCenter);
        Assert.False(sm.IsActive);
    }

    [Fact]
    public void PreSelectSeek_ForwardScrubAboveMaxSeekableCapNeverJumpsBackward()
    {
        var sm = new ThumbstickPreSelectSeekMachine();
        long dur = 600_000L;
        long currentPos = 150_000L;
        long cap = 100_000L; // progressive cap below currentPos

        // Rightward push when already past cap MUST NOT produce negative DeltaMs
        var ev = sm.Update(0.90f, 0f, 0.016f, true, currentPos, dur, maxSeekableMs: cap);
        Assert.Equal(ThumbstickPreSelectEventKind.Started, ev.Kind);
        Assert.Equal(currentPos, ev.TargetMs);
        Assert.Equal(0L, ev.DeltaMs);
        Assert.True(ev.HitSeekCap);

        // Holding right further stays pinned at currentPos (never jumps backward)
        for (int i = 0; i < 30; i++)
        {
            sm.Update(0.95f, 0f, 0.02f, true, currentPos, dur, maxSeekableMs: cap);
            Assert.Equal(currentPos, sm.TargetMs);
        }

        // Settling at center with 0 delta cancels rather than seeking backward
        sm.Update(0f, 0f, 0.02f, true, currentPos, dur, maxSeekableMs: cap);
        var settled = sm.Update(0f, 0f, 0.15f, true, currentPos, dur, maxSeekableMs: cap);
        Assert.Equal(ThumbstickPreSelectEventKind.Cancelled, settled.Kind);

        // Leftward push from above cap still scrubs backward cleanly
        sm.Reset();
        var left = sm.Update(-0.85f, 0f, 0.016f, true, currentPos, dur, maxSeekableMs: cap);
        Assert.Equal(140_000L, left.TargetMs);
        Assert.Equal(-10_000L, left.DeltaMs);
    }

    [Fact]
    public void AbLoop_ManualSeekIntoRangeWaitsForSettleAndStopsAfterMaxConsecutiveRetries()
    {
        var loop = new AbLoopStateMachine();
        Assert.True(loop.SetRange(10_000L, 20_000L, 120_000L, enable: true));

        // User was at 45s (outside) and manually seeks back into [A, B] at 15s
        loop.NotifyManualSeek(45_000L);
        Assert.True(loop.IsSuppressedByManualSeekOutside);
        loop.NotifyManualSeek(15_000L);
        Assert.False(loop.IsSuppressedByManualSeekOutside);

        // Stale pre-seek decoder frame still reporting 45s MUST NOT overwrite the manual 15s seek!
        Assert.False(loop.Evaluate(45_000L, isPlaying: true, nowSec: 1.0, out _, out bool paused0));
        Assert.False(paused0);

        // Once decoder lands at 15s (< B), loop arms cleanly
        Assert.False(loop.Evaluate(15_000L, isPlaying: true, nowSec: 1.1, out _, out _));

        // Decoder reaches B (20.1s) and gets stuck past B despite 3 jump attempts -> auto-pauses!
        Assert.True(loop.Evaluate(20_100L, true, 10.0, out long j1, out bool p1));
        Assert.Equal(10_000L, j1);
        Assert.False(p1);

        Assert.True(loop.Evaluate(20_100L, true, 12.0, out long j2, out bool p2));
        Assert.Equal(10_000L, j2);
        Assert.False(p2);

        Assert.True(loop.Evaluate(20_100L, true, 14.0, out long j3, out bool p3));
        Assert.Equal(10_000L, j3);
        Assert.False(p3);

        // 4th attempt exceeds MaxConsecutiveJumpRetries (3) -> auto-pauses A-B loop instead of infinite looping!
        Assert.False(loop.Evaluate(20_100L, true, 16.0, out _, out bool p4));
        Assert.True(p4);
        Assert.False(loop.Enabled);
        Assert.True(loop.AutoPausedAfterRetryLimit);
    }

    [Fact]
    public void FolderSeriesKey_UnrelatedBilibiliBvsAndDifferentAvmLibrariesNeverCollide()
    {
        // Two unrelated standalone Bilibili videos without seasonId MUST NOT collide on /video/
        string bv1 = FolderSeriesKeyRules.ResolveKey(
            "bilibili", "", "", bilibiliSeasonId: 0L, avmMovieId: 0,
            contentKey: "bili:BV1AA411c7m1", mediaUri: "https://www.bilibili.com/video/BV1AA411c7m1", filePath: "");
        string bv2 = FolderSeriesKeyRules.ResolveKey(
            "bilibili", "", "", bilibiliSeasonId: 0L, avmMovieId: 0,
            contentKey: "bili:BV1BB411c7m2", mediaUri: "https://www.bilibili.com/video/BV1BB411c7m2", filePath: "");
        Assert.NotEqual(bv1, bv2);
        Assert.StartsWith("bili-video:", bv1);
        Assert.StartsWith("bili-video:", bv2);

        // Bilibili videos with the same seasonId DO share a series key
        string ep1 = FolderSeriesKeyRules.ResolveKey("bilibili", "", "", bilibiliSeasonId: 44123L, 0, "bili:BV1a", "https://www.bilibili.com/video/BV1a", "");
        string ep2 = FolderSeriesKeyRules.ResolveKey("bilibili", "", "", bilibiliSeasonId: 44123L, 0, "bili:BV1b", "https://www.bilibili.com/video/BV1b", "");
        Assert.Equal("bili-season:44123", ep1);
        Assert.Equal(ep1, ep2);

        // Same numeric AVM movieId across two different libraries MUST NOT collide
        string libA = FolderSeriesKeyRules.ResolveKey("local", "", "", 0L, avmMovieId: 42, "", "", "", "", avmLibraryId: "lib-alpha", isPcFolderFile: false);
        string libB = FolderSeriesKeyRules.ResolveKey("local", "", "", 0L, avmMovieId: 42, "", "", "", "", avmLibraryId: "lib-beta", isPcFolderFile: false);
        Assert.NotEqual(libA, libB);

        // Two PC folder files in the same folder share one folder key even with distinct file/movie IDs
        string pc1 = FolderSeriesKeyRules.ResolveKey("local", "", "", 0L, avmMovieId: 100001, "", "", @"D:\Anime\Frieren\01.mkv", "", avmLibraryId: "pc-lib-1", isPcFolderFile: true);
        string pc2 = FolderSeriesKeyRules.ResolveKey("local", "", "", 0L, avmMovieId: 100002, "", "", @"D:\Anime\Frieren\02.mkv", "", avmLibraryId: "pc-lib-1", isPcFolderFile: true);
        Assert.StartsWith("folder:", pc1);
        Assert.Equal(pc1, pc2);
    }

    [Fact]
    public void Bookmarks_AddOrUpdateMatchesNormalizeParityAcross10s13s11_5s()
    {
        var list = new List<TimestampBookmark>();
        list = TimestampBookmarkRules.AddOrUpdate(list, 10_000L, 600_000L, "A", 1000L, out _, out _);
        list = TimestampBookmarkRules.AddOrUpdate(list, 13_000L, 600_000L, "B", 1001L, out _, out _);
        Assert.Equal(2, list.Count);

        // Adding 11.5s matches 10s (1.5s away) and brings it within 1.5s of 13s ->
        // in-memory AddOrUpdate MUST normalize identically to persistence reload!
        list = TimestampBookmarkRules.AddOrUpdate(list, 11_500L, 600_000L, "Mid", 1002L, out _, out bool replaced);
        Assert.True(replaced);

        var reloaded = TimestampBookmarkRules.Normalize(list, 600_000L);
        Assert.Equal(reloaded.Count, list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            Assert.Equal(reloaded[i].PositionMs, list[i].PositionMs);
            Assert.Equal(reloaded[i].Label, list[i].Label);
        }
    }

    [Fact]
    public void PerVideoSettings_SeriesLruTouchPreservesHotSeriesAndStrictJsonRejectsBadSyntax()
    {
        var doc = new PerVideoSettingsDocument();
        for (int i = 0; i < 5; i++)
            PerVideoSettingsRules.UpsertSeriesSkip(doc, $"emby-series:s:{i}", 60, 30, nowUnixMs: 100L + i, maxEntries: 10);

        // Touch series 0 so it becomes hottest in LRU
        Assert.True(PerVideoSettingsRules.TryGetSeriesSkip(doc, "emby-series:s:0", out _, nowUnixMs: 500L, touchLru: true));
        PerVideoSettingsRules.EnforceSeriesLruBound(doc, maxEntries: 3);
        Assert.Equal(3, doc.SeriesSkip.Count);
        Assert.True(PerVideoSettingsRules.TryGetSeriesSkip(doc, "emby-series:s:0", out _));
        Assert.False(PerVideoSettingsRules.TryGetSeriesSkip(doc, "emby-series:s:1", out _));
        Assert.False(PerVideoSettingsRules.TryGetSeriesSkip(doc, "emby-series:s:2", out _));

        // Strict JSON rejects unescaped control characters and leading-zero numbers
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":01,\"videos\":{},\"seriesSkip\":{}}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1,\"videos\":{\"m:0123456789abcdef01234567\":{\"bookmarks\":[{\"positionMs\":1000,\"label\":\"bad\nchar\",\"createdAtUnixMs\":1}],\"lastUpdatedUnixMs\":1}},\"seriesSkip\":{}}", out _));
        Assert.True(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1,\"videos\":{},\"seriesSkip\":{}}", out var okDoc));
        Assert.Equal(1, okDoc.Version);
    }

    [Fact]
    public void SkipIntroOutro_DeferIntroUntilPartialSeekCapReachesIntroAndRevertOutroOnFailure()
    {
        var cfg = new SkipIntroOutroConfig(introSeconds: 90, outroSeconds: 60);
        var sm = new SkipIntroOutroStateMachine();
        long dur = 1_200_000L;
        sm.BeginItem(isFreshStart: true, initialPositionMs: 0L, durationMs: dur, config: cfg);

        // Progressive seek cap only ready up to 30s -> must NOT fire partial 30s intro skip yet
        var deferred = sm.Evaluate(1_000L, dur, true, true, false, cfg, abLoopActive: false, maxSeekableMs: 30_000L);
        Assert.Equal(SkipActionKind.None, deferred.Kind);
        Assert.False(sm.IntroHandled);

        // Once cap reaches 95s -> fires full 90s intro skip
        var fired = sm.Evaluate(2_000L, dur, true, true, false, cfg, abLoopActive: false, maxSeekableMs: 95_000L);
        Assert.Equal(SkipActionKind.SkipIntro, fired.Kind);
        Assert.Equal(90_000L, fired.TargetMs);

        // Outro failure can revert OutroHandled cleanly
        var outro1 = sm.Evaluate(1_145_000L, dur, true, true, false, cfg);
        Assert.Equal(SkipActionKind.SkipOutro, outro1.Kind);
        Assert.True(sm.OutroHandled);
        sm.RevertOutroHandled();
        Assert.False(sm.OutroHandled);
        var outro2 = sm.Evaluate(1_146_000L, dur, true, true, false, cfg);
        Assert.Equal(SkipActionKind.SkipOutro, outro2.Kind);
    }

    // -------------------------------------------------------------------------
    // 9. Codex Round 2 Regression Tests (Raw Decoder A-B, 3-State EOS, Strict Root, PC folder_id, Bili :p1:cid123)
    // -------------------------------------------------------------------------

    [Fact]
    public void AbLoop_RawDecoderStuckPastBAutoPausesEvenIfPredictedPositionWereA_AndEosSuppressesDuringCooldown()
    {
        var loop = new AbLoopStateMachine();
        Assert.True(loop.SetRange(10_000L, 20_000L, 120_000L, enable: true));

        // Simulate raw decoder stuck at 20.1s (ignoring predicted EffectivePositionMs == 10s).
        // Retries 1, 2, 3 fire after ReturnGuardTimeoutSec; 4th evaluation auto-pauses loop.
        Assert.True(loop.Evaluate(20_100L, true, 1.0, out long j1, out bool p1));
        Assert.Equal(10_000L, j1);
        Assert.False(p1);
        Assert.False(loop.Evaluate(20_100L, true, 1.5, out _, out _)); // still inside return guard

        Assert.True(loop.Evaluate(20_100L, true, 3.0, out long j2, out bool p2));
        Assert.Equal(10_000L, j2);
        Assert.False(p2);

        Assert.True(loop.Evaluate(20_100L, true, 5.0, out long j3, out bool p3));
        Assert.Equal(10_000L, j3);
        Assert.False(p3);

        Assert.False(loop.Evaluate(20_100L, true, 7.0, out _, out bool p4));
        Assert.True(p4);
        Assert.False(loop.Enabled);

        // 1s loop at clip end @ 2x speed: EOS arriving during cooldown suppresses completion instead of ending/advancing!
        var eosLoop = new AbLoopStateMachine();
        Assert.True(eosLoop.SetRange(119_000L, 120_000L, 120_000L, enable: true));

        var eos1 = eosLoop.EvaluateOnPlaybackEndedState(120_000L, nowSec: 10.0, out long target1, out bool auto1);
        Assert.Equal(AbLoopEndedAction.JumpToA, eos1);
        Assert.Equal(119_000L, target1);
        Assert.False(auto1);

        // 0.50s later (2x speed hits EOS inside 0.65s cooldown) -> SuppressCompletion + arms deferred retry!
        var eosCooldown = eosLoop.EvaluateOnPlaybackEndedState(120_000L, nowSec: 10.50, out _, out bool auto2);
        Assert.Equal(AbLoopEndedAction.SuppressCompletion, eosCooldown);
        Assert.False(auto2);
        Assert.True(eosLoop.Enabled);
        Assert.True(eosLoop.HasPendingEndedRetry);

        // Even without a second EOS event (player now !IsPlaying), TickPendingEndedRetry recovers after cooldown!
        Assert.Equal(AbLoopEndedAction.SuppressCompletion, eosLoop.TickPendingEndedRetry(120_000L, nowSec: 10.60, out _, out _));
        var recovered = eosLoop.TickPendingEndedRetry(120_000L, nowSec: 10.70, out long recoveredTarget, out bool autoRec);
        Assert.Equal(AbLoopEndedAction.JumpToA, recovered);
        Assert.Equal(119_000L, recoveredTarget);
        Assert.False(autoRec);
        Assert.False(eosLoop.HasPendingEndedRetry);

        // Stale EOS while manual seek into [A, B] is still settling must suppress without overwriting manual seek
        var settleLoop = new AbLoopStateMachine();
        Assert.True(settleLoop.SetRange(118_000L, 120_000L, 120_000L, enable: true));
        settleLoop.NotifyManualSeek(119_200L);
        Assert.Equal(AbLoopEndedAction.SuppressCompletion, settleLoop.EvaluateOnPlaybackEndedState(120_000L, nowSec: 20.0, out _, out _));

        // After retry cap on repeated stuck EOS -> auto-pauses and returns None (allow normal completion)
        Assert.Equal(AbLoopEndedAction.JumpToA, eosLoop.EvaluateOnPlaybackEndedState(120_000L, nowSec: 12.0, out _, out _));
        var eosStop = eosLoop.EvaluateOnPlaybackEndedState(120_000L, nowSec: 14.0, out _, out bool autoStop);
        Assert.Equal(AbLoopEndedAction.None, eosStop);
        Assert.True(autoStop);
        Assert.False(eosLoop.Enabled);
    }

    [Fact]
    public void PerVideoSettings_StrictRootSchemaRejectsEmptyOrMalformedContainers()
    {
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1,\"videos\":{}}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1,\"seriesSkip\":{}}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":0,\"videos\":{},\"seriesSkip\":{}}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1.5,\"videos\":{},\"seriesSkip\":{}}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1,\"videos\":[],\"seriesSkip\":{}}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1,\"videos\":{},\"seriesSkip\":null}", out _));
        Assert.False(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1,\"videos\":[],\"seriesSkip\":null}", out _));
        Assert.True(PerVideoSettingsRules.TryDeserializeJson("{\"version\":1,\"videos\":{},\"seriesSkip\":{}}", out var valid));
        Assert.Equal(1, valid.Version);
    }

    [Fact]
    public void FolderSeriesKey_PcFolderIdSharesAcrossBareFilenamesAndBilibiliStripsCompactPartCid()
    {
        // Two PC folder files with bare filenames ("01.mkv", "02.mkv") share identical key via (libraryId, folderId)
        string pc1 = FolderSeriesKeyRules.ResolveKey(
            "local", "", "", 0L, avmMovieId: 1073741825, "", "avm:1073741825:1073741825",
            filePath: "01.mkv", folderGroup: "", avmLibraryId: "pc-lib-9", isPcFolderFile: true, pcFolderId: "abcdef0123456789abcdef0123456789");
        string pc2 = FolderSeriesKeyRules.ResolveKey(
            "local", "", "", 0L, avmMovieId: 1073741826, "", "avm:1073741826:1073741826",
            filePath: "02.mkv", folderGroup: "", avmLibraryId: "pc-lib-9", isPcFolderFile: true, pcFolderId: "abcdef0123456789abcdef0123456789");
        string pcOtherFolder = FolderSeriesKeyRules.ResolveKey(
            "local", "", "", 0L, avmMovieId: 1073741827, "", "avm:1073741827:1073741827",
            filePath: "01.mkv", folderGroup: "", avmLibraryId: "pc-lib-9", isPcFolderFile: true, pcFolderId: "11111111111111111111111111111111");
        Assert.StartsWith("folder:", pc1);
        Assert.Equal(pc1, pc2);
        Assert.NotEqual(pc1, pcOtherFolder);

        // Bilibili multi-part compact ":p1:cid123" and ":p2:cid456" share the same BV key,
        // while a distinct BV remains isolated; StripEpisodeSuffix handles both compact & colon forms.
        Assert.Equal("bili:bv1xx411c7md", FolderSeriesKeyRules.StripEpisodeSuffix("bili:BV1xx411c7mD:p1:cid123456"));
        Assert.Equal("bili:bv1xx411c7md", FolderSeriesKeyRules.StripEpisodeSuffix("bili:BV1xx411c7mD:p:2:cid:999"));

        string biliP1 = FolderSeriesKeyRules.ResolveKey("bilibili", "", "", 0L, 0, "bili:BV1xx411c7mD:p1:cid111", "https://www.bilibili.com/video/BV1xx411c7mD?p=1", "");
        string biliP2 = FolderSeriesKeyRules.ResolveKey("bilibili", "", "", 0L, 0, "bili:BV1xx411c7mD:p2:cid222", "https://www.bilibili.com/video/BV1xx411c7mD?p=2", "");
        string biliOther = FolderSeriesKeyRules.ResolveKey("bilibili", "", "", 0L, 0, "bili:BV1yy411c7mZ:p1:cid333", "https://www.bilibili.com/video/BV1yy411c7mZ?p=1", "");
        Assert.Equal(biliP1, biliP2);
        Assert.NotEqual(biliP1, biliOther);
    }

    [Fact]
    public void PerVideoSettingsFileIo_CorruptPrimaryQuarantinesAndPreservesBackupIntactAcrossNextSave()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "abp_pvs_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string primaryPath = Path.Combine(tempDir, "settings.json");
            string backupPath = PerVideoSettingsFileIo.GetBackupPath(primaryPath);
            string corruptPath = PerVideoSettingsFileIo.GetCorruptPath(primaryPath);

            // Save v1 then v2 so .bak holds valid v1 and primary holds valid v2
            var doc1 = new PerVideoSettingsDocument();
            PerVideoSettingsRules.UpsertVideo(doc1, "video:backup", r => r.PlaybackSpeed = 1.5f, nowUnixMs: 100L);
            Assert.True(PerVideoSettingsFileIo.WriteAtomicWithBackup(primaryPath, PerVideoSettingsRules.SerializeJson(doc1), out _));

            var doc2 = new PerVideoSettingsDocument();
            PerVideoSettingsRules.UpsertVideo(doc2, "video:v2", r => r.PlaybackSpeed = 2.0f, nowUnixMs: 200L);
            Assert.True(PerVideoSettingsFileIo.WriteAtomicWithBackup(primaryPath, PerVideoSettingsRules.SerializeJson(doc2), out _));
            Assert.True(File.Exists(backupPath));

            // Corrupt primary file on disk (empty object {} or broken JSON)
            File.WriteAllText(primaryPath, "{\"version\":1,\"videos\":[],\"seriesSkip\":null}");

            // LoadWithRecovery quarantines corrupt primary -> .corrupt and recovers valid doc1 from .bak
            var status = PerVideoSettingsFileIo.LoadWithRecovery(primaryPath, out var recovered, out _);
            Assert.Equal(PerVideoStoreLoadStatus.RecoveredFromBackup, status);
            Assert.True(File.Exists(corruptPath));
            Assert.False(File.Exists(primaryPath)); // corrupt primary moved away!
            Assert.True(File.Exists(backupPath));   // .bak preserved intact!
            Assert.True(PerVideoSettingsRules.TryGetVideo(recovered, "video:backup", out var rec));
            Assert.Equal(1.5f, rec.PlaybackSpeed.Value, 3);

            // Next save writes fresh valid primary WITHOUT rotating corrupt bytes into .bak!
            PerVideoSettingsRules.UpsertVideo(recovered, "video:v3", r => r.PlaybackSpeed = 1.25f, nowUnixMs: 300L);
            Assert.True(PerVideoSettingsFileIo.WriteAtomicWithBackup(primaryPath, PerVideoSettingsRules.SerializeJson(recovered), out _));
            Assert.True(File.Exists(primaryPath));
            Assert.True(PerVideoSettingsRules.TryDeserializeJson(File.ReadAllText(backupPath), out var bakStillValid));
            Assert.True(PerVideoSettingsRules.TryGetVideo(bakStillValid, "video:backup", out _));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void PerVideoSettingsRules_ReplayPendingOperations_PreservesSiblingFieldsAndHandlesSingleFieldClearAndRemove()
    {
        var diskBase = new PerVideoSettingsDocument();
        PerVideoSettingsRules.UpsertVideo(diskBase, "video:multi", r =>
        {
            r.PlaybackSpeed = 1.5f;
            r.SubtitleOffsetMs = 350;
            r.ChromaKeyMode = 1;
        }, nowUnixMs: 100L);
        PerVideoSettingsRules.UpsertVideo(diskBase, "video:clearField", r =>
        {
            r.PlaybackSpeed = 1.25f;
            r.ChromaKeyMode = 2;
        }, nowUnixMs: 110L);
        PerVideoSettingsRules.UpsertVideo(diskBase, "video:singleFieldClearedToEmpty", r =>
        {
            r.ChromaKeyMode = 1;
        }, nowUnixMs: 115L);
        PerVideoSettingsRules.UpsertVideo(diskBase, "video:delete", r => r.PlaybackSpeed = 1.5f, nowUnixMs: 120L);
        PerVideoSettingsRules.UpsertSeriesSkip(diskBase, "series:keep", 85, 90, nowUnixMs: 130L);
        PerVideoSettingsRules.UpsertSeriesSkip(diskBase, "series:clear", 60, 60, nowUnixMs: 140L);

        var ops = new System.Collections.Generic.List<PerVideoSettingsRules.PendingOperation>
        {
            // 1. Modifying ONLY PlaybackSpeed on video:multi MUST preserve PrimarySubtitleOffsetMs=350 and ChromaKeyMode=1!
            PerVideoSettingsRules.PendingOperation.ForUpsertVideo(
                PerVideoSettingsRules.NormalizeMediaKey("video:multi"),
                r => r.PlaybackSpeed = 2.0f,
                500L),
            // 2. Clearing ONLY ChromaKeyMode=null on video:clearField MUST preserve PlaybackSpeed=1.25 and NOT delete whole record!
            PerVideoSettingsRules.PendingOperation.ForUpsertVideo(
                PerVideoSettingsRules.NormalizeMediaKey("video:clearField"),
                r => r.ChromaKeyMode = null,
                505L),
            // 3. Clearing the sole populated field on video:singleFieldClearedToEmpty naturally prunes the now-empty record.
            PerVideoSettingsRules.PendingOperation.ForUpsertVideo(
                PerVideoSettingsRules.NormalizeMediaKey("video:singleFieldClearedToEmpty"),
                r => r.ChromaKeyMode = null,
                508L),
            // 4. Explicit RemoveVideo deletes only video:delete, plus new video & series clear.
            PerVideoSettingsRules.PendingOperation.ForRemoveVideo(
                PerVideoSettingsRules.NormalizeMediaKey("video:delete")),
            PerVideoSettingsRules.PendingOperation.ForUpsertVideo(
                PerVideoSettingsRules.NormalizeMediaKey("video:new"),
                r => r.ChromaKeyMode = 3,
                510L),
            PerVideoSettingsRules.PendingOperation.ForUpdateSeriesSkip(
                PerVideoSettingsRules.NormalizeSeriesKey("series:keep"),
                prev => new SkipIntroOutroConfig(prev.IntroSeconds + 15, prev.OutroSeconds, 515L),
                515L),
            PerVideoSettingsRules.PendingOperation.ForRemoveSeriesSkip(
                PerVideoSettingsRules.NormalizeSeriesKey("series:clear"))
        };

        var merged = PerVideoSettingsRules.ReplayPendingOperations(diskBase, ops);

        Assert.True(PerVideoSettingsRules.TryGetVideo(merged, "video:multi", out var multiRec));
        Assert.Equal(2.0f, multiRec.PlaybackSpeed.Value, 3);
        Assert.Equal(350, multiRec.SubtitleOffsetMs.Value);
        Assert.Equal(1, multiRec.ChromaKeyMode.Value);

        Assert.True(PerVideoSettingsRules.TryGetVideo(merged, "video:clearField", out var clearFieldRec));
        Assert.Equal(1.25f, clearFieldRec.PlaybackSpeed.Value, 3);
        Assert.Null(clearFieldRec.ChromaKeyMode);

        Assert.False(PerVideoSettingsRules.TryGetVideo(merged, "video:singleFieldClearedToEmpty", out _));
        Assert.False(PerVideoSettingsRules.TryGetVideo(merged, "video:delete", out _));

        Assert.True(PerVideoSettingsRules.TryGetVideo(merged, "video:new", out var newRec));
        Assert.Equal(3, newRec.ChromaKeyMode.Value);

        Assert.True(PerVideoSettingsRules.TryGetSeriesSkip(merged, "series:keep", out var keepSkip));
        Assert.Equal(100, keepSkip.IntroSeconds);
        Assert.Equal(90, keepSkip.OutroSeconds);
        Assert.False(PerVideoSettingsRules.TryGetSeriesSkip(merged, "series:clear", out _));
    }
}
