using System;
using System.Collections.Generic;
using ABPlayer.Models;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Optional rich chapter + thumbnail metadata supplied by external services (e.g. S2 EmbyChapterService)
    /// to enrich the thumbstick pre-select seek preview pill.
    /// </summary>
    public readonly struct SeekPreviewRichInfo
    {
        public readonly string ChapterTitle;
        public readonly Texture Thumbnail;
        public readonly Rect ThumbnailUv;
        public readonly long ChapterStartMs;
        public readonly long ChapterEndMs;
        public readonly int ChapterIndex;

        public SeekPreviewRichInfo(
            string chapterTitle,
            Texture thumbnail,
            Rect thumbnailUv,
            long chapterStartMs = 0L,
            long chapterEndMs = 0L,
            int chapterIndex = -1)
        {
            ChapterTitle = chapterTitle ?? "";
            Thumbnail = thumbnail;
            ThumbnailUv = thumbnailUv.width > 0f && thumbnailUv.height > 0f ? thumbnailUv : new Rect(0f, 0f, 1f, 1f);
            ChapterStartMs = chapterStartMs < 0L ? 0L : chapterStartMs;
            ChapterEndMs = chapterEndMs < ChapterStartMs ? ChapterStartMs : chapterEndMs;
            ChapterIndex = chapterIndex;
        }

        public SeekPreviewRichInfo(
            string chapterTitle,
            Texture thumbnail,
            long chapterStartMs = 0L,
            long chapterEndMs = 0L,
            int chapterIndex = -1)
            : this(chapterTitle, thumbnail, new Rect(0f, 0f, 1f, 1f), chapterStartMs, chapterEndMs, chapterIndex)
        {
        }

        public bool HasChapterTitle => !string.IsNullOrEmpty(ChapterTitle);
        public bool HasThumbnail => Thumbnail != null;
    }

    public delegate bool SeekPreviewRichProvider(string mediaKey, long targetMs, out SeekPreviewRichInfo info);

    /// <summary>
    /// Central runtime coordinator for Phase 1 playback controls:
    /// temporary hold-speed, thumbstick pre-select seek, session-only viewing input lock,
    /// A-B loop, per-video timestamp bookmarks, folder/series skip-intro/outro, and
    /// extensible PerVideoSettingsStore synchronization.
    /// </summary>
    public sealed class PlaybackControlsController : MonoBehaviour
    {
        public const string HoldBoostSpeedPrefsKey = "ABPlayer.Playback.HoldBoostSpeed";

        static PlaybackControlsController instance;
        public static PlaybackControlsController Instance => instance;
        public static bool IsViewingInputLocked => instance != null && instance.IsHandLocked;

        /// <summary>
        /// Public extensible store singleton for Wave 1A/1B consumers (S1 &amp; S4).
        /// </summary>
        public static PerVideoSettingsStore SettingsStore => PerVideoSettingsStore.Instance;

        /// <summary>
        /// S2 hook (Unity-rich): supplies chapter title + thumbnail texture (+ UV rect) for seek preview pill.
        /// </summary>
        public static SeekPreviewRichProvider RichPreviewProvider { get; set; }

        /// <summary>
        /// S2 hook (Unity-free fallback): supplies chapter title/bounds if no rich provider is registered.
        /// </summary>
        public static SeekPreviewChapterProvider ChapterInfoProvider { get; set; }

        public static void RegisterPreviewProvider(SeekPreviewRichProvider provider) => RichPreviewProvider = provider;

        public static void UnregisterPreviewProvider(SeekPreviewRichProvider provider)
        {
            if (RichPreviewProvider == provider) RichPreviewProvider = null;
        }

        readonly HoldSpeedStateMachine holdSpeed = new HoldSpeedStateMachine(HoldSpeedStateMachine.DefaultBoostSpeed);
        readonly ThumbstickPreSelectSeekMachine preSelectSeek = new ThumbstickPreSelectSeekMachine();
        readonly ViewingInputLockStateMachine inputLock = new ViewingInputLockStateMachine();
        readonly AbLoopStateMachine abLoop = new AbLoopStateMachine();
        readonly SkipIntroOutroStateMachine skipIntroOutro = new SkipIntroOutroStateMachine();
        readonly List<TimestampBookmark> currentBookmarks = new List<TimestampBookmark>();

        VideoPlayerManager manager;
        MyVulkanSurfacePlugin plugin;
        TopBarPanelView topBar;
        SubtitleController boundSubtitle;
        PlaybackControlsHud hud;

        SkipIntroOutroConfig currentSeriesSkip = new SkipIntroOutroConfig();
        string currentMediaKey = "";
        string currentSeriesKey = "";
        string currentSeriesLabel = "";
        bool itemSkipArmed;
        bool suppressSpeedPersist;
        bool suppressSubtitlePersist;
        int lastSavedSubOffsetMs;
        int lastSavedSecondarySubOffsetMs;
        ThumbstickPreSelectEvent lastPreSelectEvent;
        bool hasLastPreSelectEvent;
        bool internalSeekGuard;
        bool initialized;

        public event Action StateChanged;
        public event Action<bool> HandLockChanged;

        public string CurrentMediaKey => currentMediaKey;
        public string CurrentSeriesKey => currentSeriesKey;
        public string CurrentSeriesLabel => currentSeriesLabel;
        public bool IsHandLocked => inputLock.IsLocked;
        public float HandLockUnlockProgress01 => inputLock.UnlockProgress01;
        public bool IsHoldSpeedActive => holdSpeed.IsActive;
        public float HoldBoostSpeed => holdSpeed.BoostSpeed;
        public float ActiveHoldBoostSpeed => holdSpeed.ActiveBoostSpeed;
        public bool IsPreSelectSeekActive => preSelectSeek.IsActive;
        public bool IsPreSelectWaitingForCenter => preSelectSeek.WaitForCenter;
        public AbLoopStateMachine AbLoop => abLoop;
        public IReadOnlyList<TimestampBookmark> CurrentBookmarks => currentBookmarks;
        public SkipIntroOutroConfig CurrentSeriesSkip => currentSeriesSkip;
        public PlaybackControlsHud Hud => hud;

        internal static PlaybackControlsController EnsureCreated(
            VideoPlayerManager owner,
            MyVulkanSurfacePlugin surfacePlugin,
            TopBarPanelView bar)
        {
            if (instance)
            {
                instance.BindDependencies(owner, surfacePlugin, bar);
                return instance;
            }
            if (!owner) return null;
            var existing = owner.GetComponent<PlaybackControlsController>();
            var ctrl = existing ? existing : owner.gameObject.AddComponent<PlaybackControlsController>();
            ctrl.BindDependencies(owner, surfacePlugin, bar);
            return ctrl;
        }

        void Awake()
        {
            if (instance && instance != this)
            {
                Destroy(this);
                return;
            }
            instance = this;
            PerVideoSettingsStore.Instance.TransientLoadRecovered -= OnStoreTransientLoadRecovered;
            PerVideoSettingsStore.Instance.TransientLoadRecovered += OnStoreTransientLoadRecovered;
            LoadHoldBoostPreference();
        }

        void OnStoreTransientLoadRecovered()
        {
            if (!string.IsNullOrEmpty(currentMediaKey))
                LoadMediaStateForCurrentKey(applySpeed: true);
            if (!string.IsNullOrEmpty(currentSeriesKey))
                LoadSeriesStateForCurrentKey();
            StateChanged?.Invoke();
        }

        void BindDependencies(VideoPlayerManager owner, MyVulkanSurfacePlugin surfacePlugin, TopBarPanelView bar)
        {
            manager = owner;
            if (bar) topBar = bar;
            if (plugin != surfacePlugin)
            {
                UnsubscribePlugin();
                plugin = surfacePlugin;
                SubscribePlugin();
            }
            if (!initialized)
            {
                initialized = true;
                EnsureHud();
            }
            EnsureSubtitleSubscription();
        }

        void EnsureSubtitleSubscription()
        {
            var sub = topBar ? topBar.SubtitleController : null;
            if (boundSubtitle == sub) return;
            if (boundSubtitle) boundSubtitle.Changed -= OnSubtitleStateChanged;
            boundSubtitle = sub;
            if (boundSubtitle) boundSubtitle.Changed += OnSubtitleStateChanged;
        }

        void OnSubtitleStateChanged()
        {
            if (suppressSubtitlePersist || !boundSubtitle || boundSubtitle.IsBindingFeed || string.IsNullOrEmpty(currentMediaKey)) return;
            int pOff = boundSubtitle.PrimaryOffsetMs;
            int sOff = boundSubtitle.SecondaryOffsetMs;
            bool pChanged = pOff != lastSavedSubOffsetMs;
            bool sChanged = sOff != lastSavedSecondarySubOffsetMs;
            if (!pChanged && !sChanged) return;
            lastSavedSubOffsetMs = pOff;
            lastSavedSecondarySubOffsetMs = sOff;
            PerVideoSettingsStore.Instance.UpdateVideo(currentMediaKey, rec =>
            {
                if (pChanged) rec.SubtitleOffsetMs = pOff == 0 ? (int?)null : pOff;
                if (sChanged) rec.SecondarySubtitleOffsetMs = sOff == 0 ? (int?)null : sOff;
            });
        }

        internal void RestoreSubtitleSettingsForBoundFeed(SubtitleController sub)
        {
            if (!sub || string.IsNullOrEmpty(currentMediaKey)) return;
            if (boundSubtitle != sub) EnsureSubtitleSubscription();
            if (lastSavedSubOffsetMs == 0 && lastSavedSecondarySubOffsetMs == 0) return;
            suppressSubtitlePersist = true;
            try
            {
                sub.ApplyPerVideoSubtitleSettings(lastSavedSubOffsetMs, lastSavedSecondarySubOffsetMs, secondaryKey: "");
            }
            finally
            {
                suppressSubtitlePersist = false;
            }
        }

        void SubscribePlugin()
        {
            if (!plugin) return;
            plugin.SpeedChanged += OnPluginSpeedChanged;
            plugin.PrimarySeekRequested += OnPluginPrimarySeekRequested;
        }

        void UnsubscribePlugin()
        {
            if (!plugin) return;
            plugin.SpeedChanged -= OnPluginSpeedChanged;
            plugin.PrimarySeekRequested -= OnPluginPrimarySeekRequested;
        }

        void EnsureHud()
        {
            if (hud) return;
            var go = new GameObject("PlaybackControlsHudHost");
            go.transform.SetParent(transform, false);
            hud = go.AddComponent<PlaybackControlsHud>();
            hud.Initialize(this);
        }

        void LoadHoldBoostPreference()
        {
            try
            {
                float saved = PlayerPrefs.GetFloat(HoldBoostSpeedPrefsKey, HoldSpeedStateMachine.DefaultBoostSpeed);
                holdSpeed.SetBoostSpeed(saved);
            }
            catch
            {
                holdSpeed.SetBoostSpeed(HoldSpeedStateMachine.DefaultBoostSpeed);
            }
        }

        public void SetHoldBoostSpeed(float tierSpeed)
        {
            var transition = holdSpeed.SetBoostSpeed(tierSpeed);
            try
            {
                if (PlayerApp.GetNetworkManager()?.Connections.IsPreview != true)
                {
                    PlayerPrefs.SetFloat(HoldBoostSpeedPrefsKey, holdSpeed.BoostSpeed);
                    PlayerPrefs.Save();
                }
            }
            catch { }

            if (transition.Kind == HoldSpeedTransitionKind.BoostSpeedUpdated && plugin)
            {
                ApplySpeedWithoutPersisting(transition.TargetSpeed);
                hud?.ShowHoldSpeedBadge(transition.TargetSpeed);
            }
            StateChanged?.Invoke();
        }

        /// <summary>
        /// Drives temporary hold-speed from InputDetector.
        /// Returns the state transition so InputDetector can distinguish a quick A/X tap from a speed hold.
        /// </summary>
        public HoldSpeedTransition UpdateHoldSpeed(bool holdPressed, float dtSec, bool canBoost, float activationDelaySec)
        {
            float curSpeed = plugin ? plugin.PlaybackSpeed : 1.0f;
            var transition = holdSpeed.Update(holdPressed, dtSec, canBoost && !inputLock.IsLocked, curSpeed, activationDelaySec);
            switch (transition.Kind)
            {
                case HoldSpeedTransitionKind.Activated:
                    ApplySpeedWithoutPersisting(transition.TargetSpeed);
                    Haptics.Tick();
                    EnsureHud();
                    hud?.ShowHoldSpeedBadge(transition.TargetSpeed);
                    StateChanged?.Invoke();
                    break;
                case HoldSpeedTransitionKind.BoostSpeedUpdated:
                    ApplySpeedWithoutPersisting(transition.TargetSpeed);
                    hud?.ShowHoldSpeedBadge(transition.TargetSpeed);
                    StateChanged?.Invoke();
                    break;
                case HoldSpeedTransitionKind.Restored:
                    ApplySpeedWithoutPersisting(transition.TargetSpeed);
                    hud?.HideHoldSpeedBadge();
                    StateChanged?.Invoke();
                    break;
            }
            return transition;
        }

        public void CancelHoldSpeed(bool requireRelease = true)
        {
            if (holdSpeed.Cancel(requireRelease, out float restoreSpeed))
            {
                ApplySpeedWithoutPersisting(restoreSpeed);
                hud?.HideHoldSpeedBadge();
                StateChanged?.Invoke();
            }
        }

        public void PrepareForMediaSwitch(bool requireHoldRelease = true)
        {
            CancelHoldSpeed(requireHoldRelease);
            ResetThumbstickPreSelectSeek();
            abLoop.ResetForMediaChange();
            skipIntroOutro.Reset();
            currentBookmarks.Clear();
            currentMediaKey = "";
            currentSeriesKey = "";
            currentSeriesLabel = "";
            itemSkipArmed = false;
            if (plugin)
            {
                plugin.SetPanoVerticalOffset(0f, persist: false);
                plugin.SetChromaKeyMode(ChromaKeyMode.Off, persist: false);
            }
        }

        public void ResetThumbstickPreSelectSeek()
        {
            bool wasActive = preSelectSeek.IsActive;
            preSelectSeek.Reset();
            if (wasActive)
            {
                EndProgressBarSeekPreview(committed: false);
                hud?.HideSeekPreview();
            }
        }

        public void OnPlaybackRepeated()
        {
            skipIntroOutro.Reset();
            itemSkipArmed = false;
        }

        /// <summary>
        /// Drives thumbstick horizontal pre-select seeking from InputDetector.
        /// Accumulates preview timestamp without calling SeekTo until thumbstick returns to center.
        /// </summary>
        public ThumbstickPreSelectEvent UpdateThumbstickPreSelectSeek(
            float stickX,
            float stickY,
            float dtSec,
            bool canSeek)
        {
            if (!plugin)
                return new ThumbstickPreSelectEvent(ThumbstickPreSelectEventKind.None, 0L, 0L, 0L, 0, false, ThumbstickPreSelectPhase.Idle);

            long durationMs = plugin.currentTrackedDurationMs;
            long maxSeekableMs = plugin.HasPartialSeekCap && durationMs > 0L
                ? (long)Math.Round((double)plugin.MaxSeekProgress * durationMs)
                : -1L;

            bool effectiveCanSeek = canSeek && !inputLock.IsLocked && plugin.CanSeek && plugin.HasFrame &&
                                    !plugin.resumeTransitionActive && plugin.PlaybackError == null && durationMs > 0L;

            var ev = preSelectSeek.Update(
                stickX,
                stickY,
                dtSec,
                effectiveCanSeek,
                plugin.EffectivePositionMs,
                durationMs,
                maxSeekableMs);

            HandlePreSelectEvent(ev);
            return ev;
        }

        public bool CancelThumbstickPreSelectSeek(bool requireCenter = true, bool showFeedback = false)
        {
            var ev = preSelectSeek.Cancel(requireCenter);
            if (ev.Kind != ThumbstickPreSelectEventKind.Cancelled) return false;
            HandlePreSelectEvent(ev);
            if (showFeedback)
                ShowFeedback("已取消快进", 1.1f);
            return true;
        }

        void HandlePreSelectEvent(ThumbstickPreSelectEvent ev)
        {
            switch (ev.Kind)
            {
                case ThumbstickPreSelectEventKind.Started:
                case ThumbstickPreSelectEventKind.Updated:
                    lastPreSelectEvent = ev;
                    hasLastPreSelectEvent = true;
                    Haptics.Tick();
                    SyncProgressBarSeekPreview(ev.BaseMs, ev.TargetMs, ev.DurationMs);
                    EnsureHud();
                    TryResolvePreviewInfo(ev.TargetMs, out SeekPreviewRichInfo richInfo);
                    hud?.ShowSeekPreview(ev, richInfo);
                    break;

                case ThumbstickPreSelectEventKind.Committed:
                    hasLastPreSelectEvent = false;
                    EndProgressBarSeekPreview(committed: true);
                    hud?.HideSeekPreview();
                    if (SeekManualMs(ev.TargetMs, ev.DirectionSign, out long committedMs))
                    {
                        Haptics.Tick();
                        ShowFeedback("已跳转至 " + TimestampBookmarkRules.FormatTimestampMs(committedMs), 1.3f, peekInImmersive: false);
                    }
                    break;

                case ThumbstickPreSelectEventKind.Cancelled:
                    hasLastPreSelectEvent = false;
                    EndProgressBarSeekPreview(committed: false);
                    hud?.HideSeekPreview();
                    Haptics.Tick();
                    break;
            }
        }

        internal void RefreshActiveSeekPreviewIfMatching(string mediaKey, long targetMs)
        {
            if (!preSelectSeek.IsActive || !hasLastPreSelectEvent) return;
            if (!string.Equals(currentMediaKey, mediaKey ?? "", StringComparison.Ordinal)) return;
            if (Math.Abs(lastPreSelectEvent.TargetMs - targetMs) > 2000L) return;
            if (TryResolvePreviewInfo(lastPreSelectEvent.TargetMs, out SeekPreviewRichInfo richInfo))
                hud?.ShowSeekPreview(lastPreSelectEvent, richInfo);
        }

        public bool TryResolvePreviewInfo(long targetMs, out SeekPreviewRichInfo info)
        {
            if (RichPreviewProvider != null)
            {
                try
                {
                    if (RichPreviewProvider(currentMediaKey, targetMs, out info))
                        return true;
                }
                catch { }
            }
            if (ChapterInfoProvider != null)
            {
                try
                {
                    if (ChapterInfoProvider(currentMediaKey, targetMs, out SeekPreviewChapterInfo chapter))
                    {
                        info = new SeekPreviewRichInfo(
                            chapter.Title,
                            null,
                            chapter.ChapterStartMs,
                            chapter.ChapterEndMs,
                            chapter.ChapterIndex);
                        return true;
                    }
                }
                catch { }
            }
            info = default;
            return false;
        }

        public void SetHandLocked(bool locked)
        {
            bool changed = locked ? inputLock.Lock() : inputLock.Unlock();
            if (!changed) return;

            if (locked)
            {
                CancelHoldSpeed(requireRelease: true);
                ResetThumbstickPreSelectSeek();
                WindowPassthroughController.Instance?.CancelRedraw(notifyFeedback: false);
                ABPlayer.Interaction.CommonData.CancelPanelInteraction();
                var drawer = CatalogHomeView.Instance ? CatalogHomeView.Instance.Drawer : null;
                if (drawer && (drawer.IsOpen || drawer.CommentsOpen))
                    drawer.Close();
                PlaybackControlsDockButton.Instance?.ClosePopup();
                EnsureHud();
                hud?.SetHandLockState(true, 0f, pulseHint: true);
                Haptics.Confirm();
                PlayerApp.GetPanoModeController()?.OnHandLockChanged(true);
                PlayerApp.GetUIController()?.OnHandLockChanged(true);
            }
            else
            {
                hud?.SetHandLockState(false, 0f, pulseHint: false);
                Haptics.Confirm();
                PlayerApp.GetPanoModeController()?.OnHandLockChanged(false);
                PlayerApp.GetUIController()?.OnHandLockChanged(false);
                ShowFeedback("已解除防误触锁", 1.6f, peekInImmersive: true);
            }
            HandLockChanged?.Invoke(locked);
            StateChanged?.Invoke();
        }

        public void ToggleHandLock() => SetHandLocked(!inputLock.IsLocked);

        /// <summary>
        /// Advances deliberate back-button hold unlock while locked.
        /// Returns true on the exact frame unlock completes.
        /// </summary>
        public bool UpdateHandLockUnlockHold(bool unlockButtonHeld, float dtSec)
        {
            if (!inputLock.IsLocked) return false;
            bool unlocked = inputLock.UpdateUnlockHold(unlockButtonHeld, dtSec);
            if (unlocked)
            {
                hud?.SetHandLockState(false, 0f, pulseHint: false);
                Haptics.Confirm();
                PlayerApp.GetPanoModeController()?.OnHandLockChanged(false);
                PlayerApp.GetUIController()?.OnHandLockChanged(false);
                ShowFeedback("已解除防误触锁", 1.6f, peekInImmersive: true);
                HandLockChanged?.Invoke(false);
                StateChanged?.Invoke();
                return true;
            }
            if (unlockButtonHeld)
            {
                EnsureHud();
                hud?.SetHandLockState(true, inputLock.UnlockProgress01, pulseHint: true);
            }
            else
            {
                hud?.SetHandLockState(true, 0f, pulseHint: false);
            }
            return false;
        }

        public void NotifyLockedInputBlocked()
        {
            if (!inputLock.IsLocked) return;
            double now = Time.realtimeSinceStartupAsDouble;
            if (!inputLock.ShouldShowBlockedHint(now, 1.5)) return;
            EnsureHud();
            hud?.PulseHandLockHint();
            Haptics.Tick();
        }

        public void SetAbLoopPointA()
        {
            if (!plugin || !plugin.HasFrame) return;
            long pos = plugin.EffectivePositionMs;
            long dur = plugin.currentTrackedDurationMs;
            if (!abLoop.SetPointA(pos, dur))
            {
                ShowFeedback("视频时长不足 1 秒，无法设置 A–B 循环", 1.8f);
                return;
            }
            PersistAbLoop();
            Haptics.Click();
            ShowFeedback(abLoop.IsValidRange
                ? "A–B 循环已开启：" + FormatAbRange()
                : "已设 A 点：" + TimestampBookmarkRules.FormatTimestampMs(abLoop.StartMs.Value), 1.8f);
            StateChanged?.Invoke();
        }

        public void SetAbLoopPointB()
        {
            if (!plugin || !plugin.HasFrame) return;
            long pos = plugin.EffectivePositionMs;
            long dur = plugin.currentTrackedDurationMs;
            if (!abLoop.SetPointB(pos, dur))
            {
                ShowFeedback("视频时长不足 1 秒，无法设置 A–B 循环", 1.8f);
                return;
            }
            PersistAbLoop();
            Haptics.Click();
            ShowFeedback(abLoop.IsValidRange
                ? "A–B 循环已开启：" + FormatAbRange()
                : "已设 B 点：" + TimestampBookmarkRules.FormatTimestampMs(abLoop.EndMs.Value), 1.8f);
            StateChanged?.Invoke();
        }

        public void ToggleAbLoop()
        {
            if (!abLoop.IsValidRange)
            {
                ShowFeedback("请先设置 A 点和 B 点", 1.6f);
                return;
            }
            bool on = abLoop.Toggle();
            Haptics.Click();
            ShowFeedback(on ? "已开启 A–B 循环：" + FormatAbRange() : "已暂停 A–B 循环", 1.6f);
            StateChanged?.Invoke();
        }

        public void ClearAbLoop()
        {
            abLoop.Clear();
            PersistAbLoop();
            Haptics.Click();
            ShowFeedback("已清除 A–B 循环", 1.4f);
            StateChanged?.Invoke();
        }

        public string FormatAbRange()
        {
            string a = abLoop.StartMs.HasValue ? TimestampBookmarkRules.FormatTimestampMs(abLoop.StartMs.Value) : "--:--";
            string b = abLoop.EndMs.HasValue ? TimestampBookmarkRules.FormatTimestampMs(abLoop.EndMs.Value) : "--:--";
            return a + " → " + b;
        }

        public void AddBookmarkAtCurrentTime(string label = null)
        {
            if (!plugin || !plugin.HasFrame || string.IsNullOrEmpty(currentMediaKey)) return;
            long pos = plugin.EffectivePositionMs;
            long dur = plugin.currentTrackedDurationMs;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            TimestampBookmark created = default;
            bool replaced = false;
            PerVideoSettingsStore.Instance.UpdateVideo(currentMediaKey, rec =>
            {
                rec.Bookmarks = TimestampBookmarkRules.AddOrUpdate(
                    rec.Bookmarks, pos, dur, label, nowMs, out created, out replaced);
            });
            SyncBookmarksFromStore();
            Haptics.Confirm();
            ShowFeedback((replaced ? "已更新书签：" : "已添加书签：") + TimestampBookmarkRules.FormatTimestampMs(created.PositionMs), 1.6f);
            StateChanged?.Invoke();
        }

        public void RemoveBookmarkAt(int index)
        {
            if (index < 0 || index >= currentBookmarks.Count) return;
            long targetPosMs = currentBookmarks[index].PositionMs;
            if (!string.IsNullOrEmpty(currentMediaKey))
            {
                PerVideoSettingsStore.Instance.UpdateVideo(currentMediaKey, rec =>
                {
                    if (rec.Bookmarks == null || rec.Bookmarks.Count == 0) return;
                    for (int i = rec.Bookmarks.Count - 1; i >= 0; i--)
                    {
                        if (rec.Bookmarks[i] != null && rec.Bookmarks[i].PositionMs == targetPosMs)
                        {
                            rec.Bookmarks.RemoveAt(i);
                            break;
                        }
                    }
                });
                SyncBookmarksFromStore();
            }
            else
            {
                var updated = TimestampBookmarkRules.RemoveAt(currentBookmarks, index);
                currentBookmarks.Clear();
                currentBookmarks.AddRange(updated);
            }
            Haptics.Click();
            StateChanged?.Invoke();
        }

        void SyncBookmarksFromStore()
        {
            currentBookmarks.Clear();
            if (!string.IsNullOrEmpty(currentMediaKey) &&
                PerVideoSettingsStore.Instance.TryGetVideo(currentMediaKey, out PerVideoSettingsRecord rec, touchLru: false) &&
                rec.Bookmarks != null && rec.Bookmarks.Count > 0)
            {
                currentBookmarks.AddRange(rec.Bookmarks);
            }
        }

        public void JumpToBookmark(int index)
        {
            if (!plugin || !plugin.CanSeek || index < 0 || index >= currentBookmarks.Count) return;
            var bm = currentBookmarks[index];
            if (SeekManualMs(bm.PositionMs, 0, out long jumpedMs))
            {
                Haptics.Confirm();
                ShowFeedback("跳转到书签 " + TimestampBookmarkRules.FormatTimestampMs(jumpedMs), 1.4f);
            }
        }

        public void AdjustSeriesSkipIntro(int deltaSeconds)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!string.IsNullOrEmpty(currentSeriesKey))
            {
                PerVideoSettingsStore.Instance.UpdateSeriesSkip(currentSeriesKey, prev =>
                {
                    int baseIntro = prev != null ? prev.IntroSeconds : 0;
                    int baseOutro = prev != null ? prev.OutroSeconds : 0;
                    return new SkipIntroOutroConfig(SkipIntroOutroRules.ClampSeconds(baseIntro + deltaSeconds), baseOutro, nowMs);
                }, flushImmediately: false);
                LoadSeriesStateForCurrentKey();
                Haptics.Click();
                StateChanged?.Invoke();
                return;
            }
            int next = SkipIntroOutroRules.ClampSeconds((currentSeriesSkip != null ? currentSeriesSkip.IntroSeconds : 0) + deltaSeconds);
            SetSeriesSkip(next, currentSeriesSkip != null ? currentSeriesSkip.OutroSeconds : 0);
        }

        public void AdjustSeriesSkipOutro(int deltaSeconds)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!string.IsNullOrEmpty(currentSeriesKey))
            {
                PerVideoSettingsStore.Instance.UpdateSeriesSkip(currentSeriesKey, prev =>
                {
                    int baseIntro = prev != null ? prev.IntroSeconds : 0;
                    int baseOutro = prev != null ? prev.OutroSeconds : 0;
                    return new SkipIntroOutroConfig(baseIntro, SkipIntroOutroRules.ClampSeconds(baseOutro + deltaSeconds), nowMs);
                }, flushImmediately: false);
                LoadSeriesStateForCurrentKey();
                Haptics.Click();
                StateChanged?.Invoke();
                return;
            }
            int next = SkipIntroOutroRules.ClampSeconds((currentSeriesSkip != null ? currentSeriesSkip.OutroSeconds : 0) + deltaSeconds);
            SetSeriesSkip(currentSeriesSkip != null ? currentSeriesSkip.IntroSeconds : 0, next);
        }

        public void SetSeriesSkip(int introSeconds, int outroSeconds)
        {
            int intro = SkipIntroOutroRules.ClampSeconds(introSeconds);
            int outro = SkipIntroOutroRules.ClampSeconds(outroSeconds);
            currentSeriesSkip = new SkipIntroOutroConfig(intro, outro, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (!string.IsNullOrEmpty(currentSeriesKey))
                PerVideoSettingsStore.Instance.SetSeriesSkip(currentSeriesKey, intro, outro, flushImmediately: false);
            Haptics.Click();
            StateChanged?.Invoke();
        }

        public void ClearSeriesSkip()
        {
            currentSeriesSkip = new SkipIntroOutroConfig(0, 0, 0L);
            if (!string.IsNullOrEmpty(currentSeriesKey))
                PerVideoSettingsStore.Instance.ClearSeriesSkip(currentSeriesKey, flushImmediately: false);
            Haptics.Click();
            ShowFeedback("已重置跳过片头片尾", 1.5f);
            StateChanged?.Invoke();
        }

        internal void OnFeedSelected(
            Feed feed,
            string rawMediaKey,
            PlaybackSourceDescriptor descriptor,
            string avmLibraryId = "",
            string pcFilePath = "",
            bool isPcFolderFile = false,
            string pcFolderId = "")
        {
            PrepareForMediaSwitch(requireHoldRelease: true);

            currentMediaKey = rawMediaKey ?? "";
            ResolveSeriesIdentity(feed, descriptor, avmLibraryId, pcFilePath, isPcFolderFile, pcFolderId, out currentSeriesKey, out currentSeriesLabel);

            LoadMediaStateForCurrentKey(applySpeed: true);
            LoadSeriesStateForCurrentKey();
            StateChanged?.Invoke();
        }

        internal void RefreshResolvedMediaMetadata(
            Feed feed,
            string rawMediaKey,
            PlaybackSourceDescriptor descriptor,
            string avmLibraryId = "",
            string pcFilePath = "",
            bool isPcFolderFile = false,
            string pcFolderId = "",
            bool reloadSettings = false)
        {
            if (feed == null) return;
            string nextMediaKey = !string.IsNullOrEmpty(rawMediaKey) ? rawMediaKey : currentMediaKey;
            ResolveSeriesIdentity(feed, descriptor, avmLibraryId, pcFilePath, isPcFolderFile, pcFolderId, out string nextSeriesKey, out string nextSeriesLabel);

            bool mediaChanged = reloadSettings || !string.Equals(nextMediaKey, currentMediaKey, StringComparison.Ordinal);
            bool seriesChanged = !string.Equals(nextSeriesKey, currentSeriesKey, StringComparison.Ordinal);
            if (!mediaChanged && !seriesChanged) return;

            if (mediaChanged)
            {
                CancelHoldSpeed(requireRelease: true);
                ResetThumbstickPreSelectSeek();
                abLoop.ResetForMediaChange();
                skipIntroOutro.Reset();
                itemSkipArmed = false;
                currentBookmarks.Clear();
                currentMediaKey = nextMediaKey;
                LoadMediaStateForCurrentKey(applySpeed: true);
            }

            if (seriesChanged)
            {
                currentSeriesKey = nextSeriesKey;
                currentSeriesLabel = nextSeriesLabel;
                LoadSeriesStateForCurrentKey();
            }

            StateChanged?.Invoke();
        }

        void LoadMediaStateForCurrentKey(bool applySpeed)
        {
            currentBookmarks.Clear();
            float targetSpeed = 1.0f;
            int targetSubOff = 0;
            int targetSecondarySubOff = 0;
            float targetVrVerticalOffset = 0f;
            ChromaKeyMode targetChromaMode = ChromaKeyMode.Off;
            PerVideoSettingsRecord rec = null;
            bool found = !string.IsNullOrEmpty(currentMediaKey) &&
                PerVideoSettingsStore.Instance.TryGetVideo(currentMediaKey, out rec, touchLru: true);
            if (currentMediaKey.StartsWith("emby|emby:", StringComparison.Ordinal))
                Debug.Log($"[ABPSettings] emby=load found={found} bookmarks={rec?.Bookmarks?.Count ?? 0}");
            if (found)
            {
                if (rec.Bookmarks != null && rec.Bookmarks.Count > 0)
                    currentBookmarks.AddRange(rec.Bookmarks);
                if (rec.AbLoopStartMs.HasValue && rec.AbLoopEndMs.HasValue)
                    abLoop.SetRange(rec.AbLoopStartMs.Value, rec.AbLoopEndMs.Value, 0L, enable: false);
                if (rec.PlaybackSpeed.HasValue)
                    targetSpeed = HoldSpeedStateMachine.ClampPlaybackSpeed(rec.PlaybackSpeed.Value);
                if (rec.SubtitleOffsetMs.HasValue)
                    targetSubOff = rec.SubtitleOffsetMs.Value;
                if (rec.SecondarySubtitleOffsetMs.HasValue)
                    targetSecondarySubOff = rec.SecondarySubtitleOffsetMs.Value;
                if (rec.Vr180VerticalOffset.HasValue)
                    targetVrVerticalOffset = ChromaKeyRules.ClampVr180VerticalOffset(rec.Vr180VerticalOffset.Value);
                if (rec.ChromaKeyMode.HasValue)
                    targetChromaMode = ChromaKeyRules.SanitizeMode(rec.ChromaKeyMode.Value);
            }

            if (applySpeed && plugin)
                ApplySpeedWithoutPersisting(targetSpeed);
            if (plugin)
            {
                plugin.SetPanoVerticalOffset(targetVrVerticalOffset, persist: false);
                plugin.SetChromaKeyMode(targetChromaMode, persist: false);
            }

            lastSavedSubOffsetMs = targetSubOff;
            lastSavedSecondarySubOffsetMs = targetSecondarySubOff;
            EnsureSubtitleSubscription();
            if (boundSubtitle && !boundSubtitle.IsBindingFeed && (targetSubOff != 0 || targetSecondarySubOff != 0))
            {
                suppressSubtitlePersist = true;
                try
                {
                    boundSubtitle.ApplyPerVideoSubtitleSettings(targetSubOff, targetSecondarySubOff, secondaryKey: "");
                }
                finally
                {
                    suppressSubtitlePersist = false;
                }
            }
        }

        void LoadSeriesStateForCurrentKey()
        {
            if (!string.IsNullOrEmpty(currentSeriesKey) &&
                PerVideoSettingsStore.Instance.TryGetSeriesSkip(currentSeriesKey, out SkipIntroOutroConfig skipCfg, touchLru: true))
            {
                currentSeriesSkip = skipCfg;
            }
            else
            {
                currentSeriesSkip = new SkipIntroOutroConfig();
            }
        }

        internal void TickPlayback(long rawPositionMs, long effectivePositionMs, long durationMs, bool isPlaying, bool canSeek, bool isLive, bool startedFresh)
        {
            PerVideoSettingsStore.Instance.Tick(Time.realtimeSinceStartupAsDouble);

            if (!itemSkipArmed && durationMs > 0L)
            {
                itemSkipArmed = true;
                skipIntroOutro.BeginItem(startedFresh, effectivePositionMs, durationMs, currentSeriesSkip);
            }

            // Always evaluate A-B loop against decoder-confirmed raw PositionMs (never predicted
            // EffectivePositionMs) so issuing a jump does not prematurely clear return/retry guards.
            if (abLoop.Evaluate(rawPositionMs, isPlaying, Time.realtimeSinceStartupAsDouble, out long loopTargetMs, out bool abAutoPaused))
            {
                if (canSeek && plugin)
                {
                    SeekInternalGuarded(loopTargetMs);
                    ShowFeedback("A–B 循环 → " + TimestampBookmarkRules.FormatTimestampMs(loopTargetMs), 1.3f, peekInImmersive: false);
                }
                return;
            }
            if (abAutoPaused)
            {
                ShowFeedback("A–B 循环跳转受限，已自动暂停", 2.0f, peekInImmersive: true);
                StateChanged?.Invoke();
            }

            long maxSeekableMs = (plugin && plugin.HasPartialSeekCap && durationMs > 0L)
                ? (long)Math.Round((double)plugin.MaxSeekProgress * durationMs)
                : -1L;

            var skipEval = skipIntroOutro.Evaluate(effectivePositionMs, durationMs, isPlaying, canSeek, isLive, currentSeriesSkip, abLoop.Enabled, maxSeekableMs);
            if (skipEval.Kind == SkipActionKind.SkipIntro)
            {
                if (plugin && canSeek)
                {
                    SeekInternalGuarded(skipEval.TargetMs);
                    Haptics.Tick();
                    ShowFeedback("已自动跳过片头 → " + TimestampBookmarkRules.FormatTimestampMs(skipEval.TargetMs), 2.0f, peekInImmersive: true);
                }
            }
            else if (skipEval.Kind == SkipActionKind.SkipOutro)
            {
                if (manager != null && manager.TryCompleteForOutroSkip(out string outroFeedback))
                {
                    Haptics.Confirm();
                    if (!string.IsNullOrEmpty(outroFeedback))
                        ShowFeedback(outroFeedback, 2.0f, peekInImmersive: true);
                }
                else
                {
                    skipIntroOutro.RevertOutroHandled();
                }
            }
        }

        internal bool TryHandleAbLoopOnPlaybackEnded(long durationMs)
        {
            if (!plugin || !plugin.CanSeek) return false;
            var action = abLoop.EvaluateOnPlaybackEndedState(durationMs, Time.realtimeSinceStartupAsDouble, out long targetMs, out bool autoPaused);
            if (action == AbLoopEndedAction.JumpToA)
            {
                SeekInternalGuarded(targetMs);
                plugin.Play();
                return true;
            }
            if (action == AbLoopEndedAction.SuppressCompletion)
            {
                // Active A-B loop jump is still settling inside cooldown; suppress natural end
                // so playback does not prematurely advance to the next item.
                return true;
            }
            if (autoPaused)
            {
                ShowFeedback("A–B 循环跳转受限，已自动暂停", 2.0f, peekInImmersive: true);
                StateChanged?.Invoke();
            }
            return false;
        }

        internal void TickPendingEndedAbLoop(long rawPositionMs, bool canSeek)
        {
            if (!plugin || !canSeek || !abLoop.HasPendingEndedRetry) return;
            var action = abLoop.TickPendingEndedRetry(rawPositionMs, Time.realtimeSinceStartupAsDouble, out long targetMs, out bool autoPaused);
            if (action == AbLoopEndedAction.JumpToA)
            {
                SeekInternalGuarded(targetMs);
                plugin.Play();
            }
            else if (autoPaused)
            {
                ShowFeedback("A–B 循环跳转受限，已自动暂停", 2.0f, peekInImmersive: true);
                StateChanged?.Invoke();
            }
        }

        internal void OnLeaveFeedView()
        {
            CancelHoldSpeed(requireRelease: true);
            ResetThumbstickPreSelectSeek();
            if (inputLock.ResetOnLeavePlayback())
            {
                hud?.SetHandLockState(false, 0f, pulseHint: false);
                PlayerApp.GetPanoModeController()?.OnHandLockChanged(false);
                PlayerApp.GetUIController()?.OnHandLockChanged(false);
                HandLockChanged?.Invoke(false);
            }
            hud?.HideAll();
            abLoop.ResetForMediaChange();
            skipIntroOutro.Reset();
            currentBookmarks.Clear();
            currentMediaKey = "";
            currentSeriesKey = "";
            currentSeriesLabel = "";
            itemSkipArmed = false;
            WindowPassthroughController.Instance?.CancelRedraw(notifyFeedback: false);
            if (plugin)
            {
                plugin.SetPanoVerticalOffset(0f, persist: false);
                plugin.SetChromaKeyMode(ChromaKeyMode.Off, persist: false);
            }
            PerVideoSettingsStore.Instance.Flush();
            StateChanged?.Invoke();
        }

        void OnPluginSpeedChanged()
        {
            if (suppressSpeedPersist || holdSpeed.IsActive || !plugin || string.IsNullOrEmpty(currentMediaKey))
                return;
            float speed = plugin.PlaybackSpeed;
            PerVideoSettingsStore.Instance.UpdateVideo(currentMediaKey, rec =>
            {
                rec.PlaybackSpeed = Math.Abs(speed - 1.0f) < 0.005f ? (float?)null : speed;
            });
        }

        void OnPluginPrimarySeekRequested(long targetMs)
        {
            if (internalSeekGuard) return;
            abLoop.NotifyManualSeek(targetMs);
            long dur = plugin ? plugin.currentTrackedDurationMs : 0L;
            skipIntroOutro.NotifyManualSeek(targetMs, dur, currentSeriesSkip);
            StateChanged?.Invoke();
        }

        bool SeekManualMs(long targetMs, int directionSign, out long clampedTargetMs)
        {
            clampedTargetMs = targetMs < 0L ? 0L : targetMs;
            if (!plugin || !plugin.HasFrame || !plugin.CanSeek || plugin.PlaybackError != null)
                return false;

            long durationMs = plugin.currentTrackedDurationMs;
            if (durationMs <= 0L)
            {
                ShowFeedback("视频时长未就绪，稍后再试", 1.8f, peekInImmersive: false);
                return false;
            }

            long maxSeekableMs = plugin.HasPartialSeekCap
                ? (long)Math.Round((double)plugin.MaxSeekProgress * durationMs)
                : durationMs;
            if (maxSeekableMs <= 0L)
            {
                ShowFeedback("视频时长未就绪，稍后再试", 1.8f, peekInImmersive: false);
                return false;
            }

            if (directionSign > 0 && plugin.HasPartialSeekCap && plugin.EffectivePositionMs >= maxSeekableMs)
            {
                ShowFeedback("已到达当前可拖动进度上限", 1.8f, peekInImmersive: false);
                return false;
            }

            long upper = Math.Min(durationMs, maxSeekableMs);
            clampedTargetMs = clampedTargetMs < 0L ? 0L : (clampedTargetMs > upper ? upper : clampedTargetMs);
            float norm = Mathf.Clamp01((float)((double)clampedTargetMs / durationMs));
            // Route through SeekToPosition so ManualSeekCount increments and ClampSeekProgress applies.
            plugin.SeekToPosition(norm);
            return true;
        }

        void SeekInternalGuarded(long targetMs)
        {
            if (!plugin) return;
            long clampedMs = targetMs < 0L ? 0L : targetMs;
            long durationMs = plugin.currentTrackedDurationMs;
            if (durationMs > 0L)
            {
                long maxSeekableMs = plugin.HasPartialSeekCap
                    ? (long)Math.Round((double)plugin.MaxSeekProgress * durationMs)
                    : durationMs;
                long upper = Math.Min(durationMs, maxSeekableMs);
                if (clampedMs > upper) clampedMs = upper;
            }
            internalSeekGuard = true;
            try
            {
                plugin.SeekToPositionMs(clampedMs);
            }
            finally
            {
                internalSeekGuard = false;
            }
        }

        void ApplySpeedWithoutPersisting(float speed)
        {
            if (!plugin) return;
            suppressSpeedPersist = true;
            try
            {
                plugin.SetPlaybackSpeed(speed, persist: false);
            }
            finally
            {
                suppressSpeedPersist = false;
            }
        }

        void PersistAbLoop()
        {
            if (string.IsNullOrEmpty(currentMediaKey)) return;
            long? a = abLoop.IsValidRange ? abLoop.StartMs : (long?)null;
            long? b = abLoop.IsValidRange ? abLoop.EndMs : (long?)null;
            PerVideoSettingsStore.Instance.UpdateVideo(currentMediaKey, rec =>
            {
                rec.AbLoopStartMs = a;
                rec.AbLoopEndMs = b;
            });
        }

        void PersistBookmarks()
        {
            if (string.IsNullOrEmpty(currentMediaKey)) return;
            var snapshot = new List<TimestampBookmark>(currentBookmarks.Count);
            for (int i = 0; i < currentBookmarks.Count; i++)
                snapshot.Add(currentBookmarks[i].Clone());
            PerVideoSettingsStore.Instance.UpdateVideo(currentMediaKey, rec =>
            {
                rec.Bookmarks = snapshot;
            });
        }

        void ResolveSeriesIdentity(
            Feed feed,
            PlaybackSourceDescriptor descriptor,
            string avmLibraryId,
            string pcFilePath,
            bool isPcFolderFile,
            string pcFolderId,
            out string seriesKey,
            out string scopeLabel)
        {
            seriesKey = "";
            scopeLabel = "当前目录/剧集";
            if (feed == null) return;

            var media = feed.catalogMedia;
            string source = descriptor != null && !string.IsNullOrEmpty(descriptor.Source)
                ? descriptor.Source
                : (media != null ? media.Source ?? "" : "");
            string embyServerId = descriptor != null ? descriptor.EmbyServerId ?? "" : "";
            string embySeriesId = "";
            string embySeriesName = "";

            if (string.Equals(source, RemoteMediaRules.EmbySourceId, StringComparison.OrdinalIgnoreCase))
            {
                var embyClient = PlayerApp.GetNetworkManager()?.EmbyClient;
                string lookupUri = media != null ? media.Uri : "";
                if (string.IsNullOrEmpty(lookupUri) && !string.IsNullOrEmpty(embyServerId) && descriptor != null && !string.IsNullOrEmpty(descriptor.EmbyItemId))
                    lookupUri = RemoteMediaRules.BuildEmbyItemUri(embyServerId, descriptor.EmbyItemId);
                if (embyClient != null && !string.IsNullOrEmpty(lookupUri) &&
                    embyClient.TryGetEpisodeSeriesInfo(lookupUri, out string sid, out _, out string sname))
                {
                    embySeriesId = sid;
                    embySeriesName = sname;
                }
            }

            long biliSeasonId = descriptor != null ? descriptor.BilibiliSeasonId : 0L;
            int avmMovieId = feed.avmMovieId > 0 ? feed.avmMovieId : (descriptor != null ? descriptor.AvmMovieId : 0);
            bool pcFile = isPcFolderFile || (media != null && media.IsPcFile);
            string resolvedLibId = !string.IsNullOrEmpty(avmLibraryId)
                ? avmLibraryId
                : (media != null && !string.IsNullOrEmpty(media.LibraryId)
                    ? media.LibraryId
                    : (PlayerApp.GetNetworkManager()?.avmOrigin ?? ""));
            string resolvedPcFolderId = !string.IsNullOrEmpty(pcFolderId)
                ? pcFolderId
                : (pcFile && media != null ? media.Value ?? "" : "");
            string contentKey = descriptor != null && !string.IsNullOrEmpty(descriptor.ContentKey)
                ? descriptor.ContentKey
                : (feed.uuid ?? "");
            string mediaUri = media != null ? media.Uri ?? "" : feed.video_url ?? "";
            string filePath = !string.IsNullOrEmpty(pcFilePath)
                ? pcFilePath
                : (media != null ? media.DeviceFilePath ?? "" : "");
            string folderGroup = media != null ? media.Group ?? "" : "";

            seriesKey = FolderSeriesKeyRules.ResolveKey(
                source,
                embyServerId,
                embySeriesId,
                biliSeasonId,
                avmMovieId,
                contentKey,
                mediaUri,
                filePath,
                folderGroup,
                resolvedLibId,
                pcFile,
                resolvedPcFolderId);

            if (!string.IsNullOrEmpty(embySeriesName))
                scopeLabel = "剧集：" + TruncateLabel(embySeriesName, 14);
            else if (!string.IsNullOrEmpty(embySeriesId))
                scopeLabel = "Emby 剧集";
            else if (biliSeasonId > 0L)
                scopeLabel = "番剧合集";
            else if (seriesKey.StartsWith("bili-video:", StringComparison.Ordinal))
                scopeLabel = "当前 B站视频";
            else if (seriesKey.StartsWith("avm-movie:", StringComparison.Ordinal))
                scopeLabel = "当前影片合集";
            else if (seriesKey.StartsWith("folder:", StringComparison.Ordinal))
                scopeLabel = "当前文件夹";
            else
                scopeLabel = "当前视频系列";
        }

        static string TruncateLabel(string text, int maxLen)
        {
            string s = (text ?? "").Trim();
            return s.Length > maxLen ? s.Substring(0, maxLen) + "…" : s;
        }

        void SyncProgressBarSeekPreview(long baseMs, long targetMs, long durationMs)
        {
            if (plugin && plugin.IsPanoMode.Value)
            {
                ABPlayer.Interaction.CommonData.GetPanoModeController()?.UpdateGestureSeekPreview(baseMs, targetMs, durationMs);
                return;
            }
            var progress = ABPlayer.Interaction.CommonData.GetVideoProgressController();
            if (!progress) return;
            if (!progress.IsGestureSeekPreviewActive)
                progress.BeginGestureSeekPreview(baseMs, durationMs);
            progress.UpdateGestureSeekPreview(targetMs, durationMs);
        }

        void EndProgressBarSeekPreview(bool committed)
        {
            ABPlayer.Interaction.CommonData.GetVideoProgressController()?.EndGestureSeekPreview(committed);
            ABPlayer.Interaction.CommonData.GetPanoModeController()?.EndGestureSeekPreview(committed);
        }

        void ShowFeedback(string message, float seconds = 2.0f, bool peekInImmersive = false)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            topBar?.ShowFeedback(message, seconds, peekInImmersive: peekInImmersive);
        }

        void OnDestroy()
        {
            PerVideoSettingsStore.Instance.TransientLoadRecovered -= OnStoreTransientLoadRecovered;
            if (boundSubtitle)
            {
                boundSubtitle.Changed -= OnSubtitleStateChanged;
                boundSubtitle = null;
            }
            UnsubscribePlugin();
            PerVideoSettingsStore.Instance.Flush();
            if (hud) Destroy(hud.gameObject);
            if (instance == this) instance = null;
        }
    }
}
