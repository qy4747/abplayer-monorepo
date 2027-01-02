using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ABPlayer.Models;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Orchestrates PICO Space Pro on-device offline real-time ASR subtitles + optional live translation:
    /// - Owns on-demand <see cref="OfflineAsrModelStore"/> (SenseVoice / Moonshine),
    ///   <see cref="OfflineAsrCacheStore"/> (media-keyed local subtitle cache for zero-latency replay),
    ///   and <see cref="OfflineAsrTranslator"/> (free/custom HTTP translation with timeout fallback).
    /// - Drives the independent Java/JNI lookahead audio pipeline (<c>com.abplayer.xr.NativeAsrPipeline</c>)
    ///   8-15s ahead of playback, cancelling &amp; rebuilding immediately on Seek / Pause / Source switch.
    /// - Feeds timestamped original + translated cues straight into <see cref="SubtitleController"/>'s
    ///   existing dual-text pipeline without touching Quest main or breaking embedded/external subtitles.
    /// </summary>
    public sealed class OfflineAsrController
    {
        const string SelectedModelPrefsKey = "ABPlayer.OfflineAsr.SelectedModelId";
        const string LookaheadMsPrefsKey = "ABPlayer.OfflineAsr.LookaheadMs";
        const double PollIntervalSec = 0.12;
        const double ClockSyncIntervalSec = 0.25;
        const double CacheTranslationScanIntervalSec = 1.0;
        const double CacheFlushDebounceSec = 4.0;
        const double BudgetCheckIntervalSec = 2.0;
        const double BudgetRebuildCooldownSec = 3.0;
        const double BudgetRecoveryHysteresisSec = 12.0;

        readonly SubtitleController subtitleController;
        readonly MyVulkanSurfacePlugin player;
        readonly VideoPlayerManager manager;
        readonly Action<string> feedbackSink;

        readonly OfflineAsrModelStore modelStore;
        readonly OfflineAsrCacheStore cacheStore;
        readonly OfflineAsrTranslator translator;
        readonly OfflineAsrGenerationGuard generationGuard = new OfflineAsrGenerationGuard();

        string selectedModelId = OfflineAsrRules.SenseVoiceSmallModelId;
        int lookaheadMs = OfflineAsrRules.DefaultLookaheadMs;

        Feed boundFeed;
        string boundSourceUri = "";
        int boundRequestedPart;
        long boundBilibiliCid;
        string boundRawMediaKey = "";
        string boundNormalizedMediaKey = "";
        string boundCacheKey = "";

        bool offlineAsrEnabled;
        bool liveAsrRequested;
        bool pendingAutoRebuildOnSourceReady;
        PlaybackSourceDescriptor lastConsumedDescriptorRef;
        PlaybackSourceDescriptor prevBoundFeedDescriptorRef;
        PlaybackSourceDescriptor staleDescriptorAtBindRef;
        bool suspendedByGlobalSubtitleOff;
        bool servedFromCompleteCache;
        int nativeSessionGen;
        int lastObservedSeekEpoch;
        int lastStatusSeekEpoch;
        long lastClockPlaybackMs = -1L;
        bool lastClockPlaying;
        long sessionDecodedUpToMs = -1L;
        long sessionSegmentStartMs = -1L;
        long sessionInferredUpToMs = -1L;
        bool sessionAllInferredEos;
        int eosFlushedForGen;
        string detectedSourceLanguage = "";
        string activeTranslationLanguage = "";
        string statusMessage = "";

        readonly List<ParsedSubtitleCue> mergedCues = new List<ParsedSubtitleCue>();
        readonly List<OfflineAsrTimeRange> coveredRanges = new List<OfflineAsrTimeRange>();
        SubtitleTrack liveTrack;

        volatile bool modelStoreChangedFromWorker;
        bool cacheDirty;
        bool lastCacheSaveFailed;
        double nextPollAtSec;
        double nextClockSyncAtSec;
        double nextCacheTranslateAtSec;
        double flushCacheAtSec = -1.0;
        double nextBudgetCheckAtSec;
        double nextBudgetUpgradeAllowedAtSec;
        double nextBudgetDowngradeAllowedAtSec;
        double budgetRecoveryEligibleSinceSec = -1.0;
        int activeBudgetThreads;
        bool activeBudgetPaused;
        string activeBudgetNote = "";
        bool disposed;

        public event Action StateChanged;

        public OfflineAsrModelStore ModelStore => modelStore;
        public OfflineAsrCacheStore CacheStore => cacheStore;
        public OfflineAsrTranslator Translator => translator;
        public string SelectedModelId => selectedModelId;
        public int LookaheadMs => lookaheadMs;
        public bool IsEnabled => offlineAsrEnabled;
        public bool IsActiveOrPending => offlineAsrEnabled || pendingAutoRebuildOnSourceReady;
        public bool IsRunning => offlineAsrEnabled && (nativeSessionGen > 0 || servedFromCompleteCache);
        public bool IsServedFromCache => servedFromCompleteCache;
        public string StatusMessage => statusMessage;
        public int CueCount => mergedCues.Count;

        public OfflineAsrController(
            SubtitleController owner,
            MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager,
            Action<string> onFeedback = null)
        {
            subtitleController = owner;
            player = videoPlayer;
            manager = playerManager;
            feedbackSink = onFeedback;

            string baseDir = ResolveStorageRoot();
            modelStore = new OfflineAsrModelStore(Path.Combine(baseDir, "models"));
            cacheStore = new OfflineAsrCacheStore(Path.Combine(baseDir, "cache"));
            translator = new OfflineAsrTranslator();

            modelStore.StateChanged += OnModelStoreWorkerChanged;
            translator.CueTranslated += OnCueTranslated;
            translator.ConfigChanged += OnTranslatorConfigChanged;
            translator.DegradeNoticeChanged += NotifyStateChanged;

            if (player != null)
                player.PrimarySeekRequested += OnPlayerPrimarySeekRequested;

            LoadPreferences();
        }

        static string ResolveStorageRoot()
        {
            try
            {
                string root = Application.persistentDataPath;
                if (!string.IsNullOrEmpty(root))
                    return Path.Combine(root, "offline_asr");
            }
            catch { }
            return Path.Combine(Path.GetTempPath(), "abplayer_offline_asr");
        }

        static bool CanPersist()
        {
            try
            {
                var net = PlayerApp.GetNetworkManager();
                return net == null || net.Connections == null || !net.Connections.IsPreview;
            }
            catch
            {
                return false;
            }
        }

        void LoadPreferences()
        {
            if (!CanPersist()) return;
            try
            {
                string savedModel = PlayerPrefs.GetString(SelectedModelPrefsKey, OfflineAsrRules.SenseVoiceSmallModelId);
                if (modelStore.FindManifest(savedModel) != null)
                    selectedModelId = savedModel;
                lookaheadMs = OfflineAsrRules.ClampLookaheadMs(
                    PlayerPrefs.GetInt(LookaheadMsPrefsKey, OfflineAsrRules.DefaultLookaheadMs));
            }
            catch { }
        }

        void SavePreferences()
        {
            if (!CanPersist()) return;
            try
            {
                PlayerPrefs.SetString(SelectedModelPrefsKey, selectedModelId);
                PlayerPrefs.SetInt(LookaheadMsPrefsKey, lookaheadMs);
                PlayerPrefs.Save();
            }
            catch { }
        }

        void OnModelStoreWorkerChanged()
        {
            modelStoreChangedFromWorker = true;
        }

        void OnTranslatorConfigChanged()
        {
            var mode = translator.Config.Mode;
            string nextTarget = translator.Config.TargetLanguage ?? "zh-Hans";

            if (mode == OfflineAsrTranslationMode.Off)
            {
                // Immediately hide existing translated lines in display track without destroying original text (P1-09).
                if (liveTrack != null)
                {
                    for (int i = 0; i < liveTrack.Cues.Count; i++)
                        liveTrack.Cues[i].Translation = "";
                    liveTrack.TranslationLanguage = "";
                    liveTrack.Kind = "offline_asr";
                    liveTrack.RebuildIndex();
                    subtitleController?.RefreshOfflineAsrTrackVisuals(statusMessage);
                }
                NotifyStateChanged();
                return;
            }

            if (mode == OfflineAsrTranslationMode.FreeWeb)
            {
                feedbackSink?.Invoke("已开启在线免费翻译：仅发送字幕文本至 MyMemory（失败回退 Google），不上传音频");
            }

            // Target language changed: clear mismatched translations so languages never mix (P1-09).
            if (!string.Equals(activeTranslationLanguage, nextTarget, StringComparison.OrdinalIgnoreCase))
            {
                activeTranslationLanguage = nextTarget;
                for (int i = 0; i < mergedCues.Count; i++)
                    mergedCues[i].Translation = "";
                if (liveTrack != null)
                {
                    for (int i = 0; i < liveTrack.Cues.Count; i++)
                        liveTrack.Cues[i].Translation = "";
                    liveTrack.TranslationLanguage = nextTarget;
                    liveTrack.Kind = "offline_asr";
                    liveTrack.RebuildIndex();
                    subtitleController?.RefreshOfflineAsrTrackVisuals(statusMessage);
                }
            }
            else if (offlineAsrEnabled && mergedCues.Count > 0)
            {
                // Re-enabling the same target language restores already-translated lines immediately.
                PushLiveTrackToSubtitleController(statusMessage, silent: true);
            }

            if (offlineAsrEnabled && mergedCues.Count > 0)
                EnqueueMissingTranslationsNearPlayback();
            NotifyStateChanged();
        }

        public void SetSelectedModelId(string modelId)
        {
            var manifest = modelStore.FindManifest(modelId);
            if (manifest == null) return;
            if (string.Equals(selectedModelId, manifest.ModelId, StringComparison.OrdinalIgnoreCase)) return;

            bool wasEnabled = offlineAsrEnabled;

            // Flush & reset ALL per-model state BEFORE mutating selectedModelId / cache key (P1-06).
            FlushCacheIfDirty();
            StopSessionInternal(clearSubtitleTrack: wasEnabled);
            ResetInMemoryMediaState();

            selectedModelId = manifest.ModelId;
            SavePreferences();
            RecomputeCacheKey();

            if (wasEnabled)
            {
                offlineAsrEnabled = false;
                if (!EnableOfflineAsr(out _))
                {
                    statusMessage = "已切换模型，请先下载 " + manifest.DisplayName;
                    feedbackSink?.Invoke(statusMessage);
                }
            }
            NotifyStateChanged();
        }

        public void SetLookaheadMs(int ms)
        {
            int clamped = OfflineAsrRules.ClampLookaheadMs(ms);
            if (lookaheadMs == clamped) return;
            lookaheadMs = clamped;
            SavePreferences();
            NotifyStateChanged();
        }

        public void BindMedia(Feed feed, string sourceUri)
        {
            bool shouldRebuildForNewSource = (offlineAsrEnabled || pendingAutoRebuildOnSourceReady) &&
                feed != null && subtitleController != null && subtitleController.Enabled;
            bool sameFeedAndUri = feed != null && ReferenceEquals(boundFeed, feed) &&
                string.Equals(boundSourceUri, sourceUri ?? "", StringComparison.Ordinal) &&
                feed.requestedPart == boundRequestedPart &&
                feed.bilibiliCid == boundBilibiliCid;
            PlaybackSourceDescriptor prevActiveDesc = manager != null ? manager.ActiveSourceDescriptor : null;
            PlaybackSourceDescriptor curFeedDesc = feed != null ? feed.sourceDescriptor : null;
            if (!sameFeedAndUri)
            {
                if (curFeedDesc != null &&
                    (ReferenceEquals(curFeedDesc, lastConsumedDescriptorRef) ||
                     ReferenceEquals(curFeedDesc, prevBoundFeedDescriptorRef)))
                {
                    // Emby/online episode switches can fire BindMedia via SyncExternalEpisode before
                    // ApplyResolvedDescriptor replaces feed.sourceDescriptor with the new episode's descriptor.
                    staleDescriptorAtBindRef = curFeedDesc;
                }
                else if (prevActiveDesc != null &&
                    (ReferenceEquals(prevActiveDesc, lastConsumedDescriptorRef) ||
                     ReferenceEquals(prevActiveDesc, prevBoundFeedDescriptorRef) ||
                     (curFeedDesc == null && !ReferenceEquals(boundFeed, feed))))
                {
                    staleDescriptorAtBindRef = prevActiveDesc;
                }
                else
                {
                    staleDescriptorAtBindRef = null;
                }
            }
            else
            {
                staleDescriptorAtBindRef = null;
            }

            FlushCacheIfDirty();
            StopSessionInternal(clearSubtitleTrack: false);
            ResetInMemoryMediaState();

            boundFeed = feed;
            boundSourceUri = sourceUri ?? "";
            boundRequestedPart = feed != null ? feed.requestedPart : 0;
            boundBilibiliCid = feed != null ? feed.bilibiliCid : 0L;
            prevBoundFeedDescriptorRef = curFeedDesc ?? prevActiveDesc;
            boundRawMediaKey = ResolveRawMediaKey(feed, manager, boundSourceUri);
            boundNormalizedMediaKey = OfflineAsrRules.NormalizeMediaKeyForAsrCache(boundRawMediaKey);
            RecomputeCacheKey();

            offlineAsrEnabled = false;
            liveAsrRequested = false;
            pendingAutoRebuildOnSourceReady = false;
            suspendedByGlobalSubtitleOff = false;

            if (feed == null)
            {
                staleDescriptorAtBindRef = null;
                prevBoundFeedDescriptorRef = null;
                NotifyStateChanged();
                return;
            }

            // O(1) disk presence check on BindMedia without blocking main thread parsing JSON (P2-06).
            if (!string.IsNullOrEmpty(boundCacheKey) && cacheStore.Exists(boundCacheKey))
                statusMessage = "检测到本地离线字幕缓存（点击开启零延迟加载）";

            // Auto-rebuild offline ASR on source switch when user kept offline ASR active (P1-03 / P1-11).
            if (shouldRebuildForNewSource)
            {
                // Defer auto-rebuild for any resolver-backed source (AVM, Emby, Cloud, Bilibili)
                // until its fresh PlaybackSourceDescriptor arrives, never treating webpage identity URLs as media.
                var readyDesc = GetValidatedDescriptorForFeed(feed, manager, staleDescriptorAtBindRef);
                bool resolverBacked = IsResolverBackedCatalogSource(feed, boundSourceUri);
                bool needsAsyncDescriptor = readyDesc == null
                    && !IsSmbPlayableSource(feed, null, boundSourceUri)
                    && (resolverBacked || (!IsDirectlyPlayableSourceUri(boundSourceUri) && feed.catalogMedia != null));
                if (needsAsyncDescriptor)
                {
                    pendingAutoRebuildOnSourceReady = true;
                    statusMessage = "等待片源解析后自动重建离线字幕…";
                    NotifyStateChanged();
                    return;
                }
                EnableOfflineAsr(out _);
                return;
            }
            NotifyStateChanged();
        }

        public void OnGlobalSubtitlesEnabledChanged(bool globalEnabled)
        {
            if (!globalEnabled)
            {
                if (offlineAsrEnabled)
                {
                    // Suspend ASR & translation cleanly when master subtitle toggle is turned off (P2-11).
                    suspendedByGlobalSubtitleOff = true;
                    FlushCacheIfDirty();
                    if (nativeSessionGen > 0) NotifyNativePause(nativeSessionGen);
                    translator.CancelAll();
                    statusMessage = "字幕总开关已关，离线转写已暂停";
                    NotifyStateChanged();
                }
            }
            else if (suspendedByGlobalSubtitleOff)
            {
                suspendedByGlobalSubtitleOff = false;
                if (offlineAsrEnabled && !servedFromCompleteCache && liveAsrRequested)
                {
                    var manifest = modelStore.FindManifest(selectedModelId);
                    var budget = EvaluateRuntimeBudget(manifest);
                    activeBudgetNote = budget.DowngradeNote;
                    if (budget.ShouldPauseLookahead || activeBudgetPaused)
                    {
                        activeBudgetPaused = true;
                        budgetRecoveryEligibleSinceSec = -1.0;
                        statusMessage = string.IsNullOrEmpty(budget.DowngradeNote)
                            ? "高负载暂停离线转写"
                            : budget.DowngradeNote;
                        NotifyStateChanged();
                        return;
                    }
                    if (nativeSessionGen > 0)
                    {
                        long pos = player ? Math.Max(0L, player.EffectivePositionMs) : 0L;
                        bool playing = player && player.IsPlaying.Value;
                        // Reset coverage segment origin to the actual resume point so skipped audio is NEVER marked covered (P1-A).
                        lastClockPlaybackMs = pos;
                        lastClockPlaying = playing;
                        sessionSegmentStartMs = Math.Max(0L, pos - OfflineAsrRules.BackfillBehindPlaybackMs);
                        sessionInferredUpToMs = sessionSegmentStartMs;
                        PushNativeClock(nativeSessionGen, pos, playing);
                        statusMessage = playing ? "已恢复离线前瞻转写" : "已暂停前瞻转写";
                        NotifyStateChanged();
                    }
                }
            }
        }

        public bool ToggleOfflineAsr(out bool needsModelDownload)
        {
            needsModelDownload = false;
            if (offlineAsrEnabled)
            {
                DisableOfflineAsr(restoreFallback: true);
                return false;
            }
            return EnableOfflineAsr(out needsModelDownload);
        }

        public bool EnableOfflineAsr(out bool needsModelDownload)
        {
            needsModelDownload = false;
            if (boundFeed == null)
            {
                statusMessage = "请先播放视频后再开启离线字幕";
                feedbackSink?.Invoke(statusMessage);
                NotifyStateChanged();
                return false;
            }

            if (subtitleController != null && !subtitleController.Enabled)
                subtitleController.SetEnabled(true);
            suspendedByGlobalSubtitleOff = false;

            // Fast path: zero inference latency when validated complete local cache exists!
            if (TryHydrateFromCache(out bool isCompleteCache))
            {
                offlineAsrEnabled = true;
                servedFromCompleteCache = isCompleteCache;
                liveAsrRequested = false;
                subtitleController?.ClaimPrimaryForOfflineAsr();
                generationGuard.BeginSession(boundNormalizedMediaKey);
                lastObservedSeekEpoch = generationGuard.SeekEpoch;
                PushLiveTrackToSubtitleController(
                    isCompleteCache
                        ? $"离线字幕缓存命中（零延迟 · {mergedCues.Count} 句）"
                        : $"已加载离线缓存（{mergedCues.Count} 句）",
                    silent: false);

                if (translator.Config.Mode != OfflineAsrTranslationMode.Off)
                    EnqueueMissingTranslationsNearPlayback();

                if (isCompleteCache)
                {
                    statusMessage = $"离线字幕（本地缓存 · {mergedCues.Count} 句）";
                    NotifyStateChanged();
                    return true;
                }
            }

            // Need live lookahead inference for uncached regions.
            if (IsSmbPlayableSource(boundFeed, manager, boundSourceUri))
            {
                if (offlineAsrEnabled)
                {
                    liveAsrRequested = false;
                    statusMessage = "仅显示本地缓存（SMB 片源暂不支持继续实时转写）";
                    NotifyStateChanged();
                    return true;
                }
                statusMessage = "局域网 SMB 片源暂不支持端侧离线转写，请使用内封或外挂字幕";
                feedbackSink?.Invoke(statusMessage);
                NotifyStateChanged();
                return false;
            }

            if (!modelStore.IsModelInstalled(selectedModelId))
            {
                if (!offlineAsrEnabled)
                {
                    var manifest = modelStore.FindManifest(selectedModelId);
                    string name = manifest != null ? manifest.DisplayName : selectedModelId;
                    statusMessage = "未安装离线模型：" + name + "（请前往模型管理下载）";
                    feedbackSink?.Invoke(statusMessage);
                    needsModelDownload = true;
                    NotifyStateChanged();
                    return false;
                }
                liveAsrRequested = false;
                statusMessage = "仅显示本地缓存（下载模型后可继续实时转写）";
                NotifyStateChanged();
                return true;
            }

            offlineAsrEnabled = true;
            servedFromCompleteCache = false;
            liveAsrRequested = true;
            bool started = StartSessionInternal();
            if (started)
            {
                // Claim primary subtitle ownership immediately so any in-flight auto-lookup cannot race and cancel ASR.
                subtitleController?.ClaimPrimaryForOfflineAsr();
            }
            else
            {
                liveAsrRequested = false;
            }
            NotifyStateChanged();
            return started;
        }

        public void DisableOfflineAsr(bool restoreFallback = true)
        {
            pendingAutoRebuildOnSourceReady = false;
            liveAsrRequested = false;
            if (!offlineAsrEnabled && nativeSessionGen == 0) return;
            FlushCacheIfDirty();
            StopSessionInternal(clearSubtitleTrack: restoreFallback);
            offlineAsrEnabled = false;
            suspendedByGlobalSubtitleOff = false;
            servedFromCompleteCache = false;
            statusMessage = "离线语音字幕已关闭";
            NotifyStateChanged();
        }

        public void OnExternalPrimaryTrackSelected()
        {
            pendingAutoRebuildOnSourceReady = false;
            if (!offlineAsrEnabled && nativeSessionGen == 0) return;
            FlushCacheIfDirty();
            StopSessionInternal(clearSubtitleTrack: false);
            offlineAsrEnabled = false;
            suspendedByGlobalSubtitleOff = false;
            servedFromCompleteCache = false;
            statusMessage = "";
            NotifyStateChanged();
        }

        public long ClearAllModelsAndCache()
        {
            DisableOfflineAsr(restoreFallback: true);
            ResetInMemoryMediaState();
            long freedModels = modelStore.ClearAllModels();
            long freedCache = cacheStore.ClearAll();
            statusMessage = "已清理模型与离线字幕缓存（释放 " + OfflineAsrRules.FormatByteSize(freedModels + freedCache) + "）";
            feedbackSink?.Invoke(statusMessage);
            NotifyStateChanged();
            return freedModels + freedCache;
        }

        public long ClearSubtitleCacheOnly()
        {
            bool wasActive = offlineAsrEnabled;
            bool wasCacheOnly = offlineAsrEnabled && servedFromCompleteCache;
            // Clear dirty state BEFORE stopping/disabling so FlushCacheIfDirty() never re-writes the deleted cache (P2-07).
            cacheDirty = false;
            flushCacheAtSec = -1.0;
            lastCacheSaveFailed = false;
            long freed = cacheStore.ClearAll();

            if (wasCacheOnly)
            {
                DisableOfflineAsr(restoreFallback: true);
                ResetInMemoryMediaState();
            }
            else
            {
                mergedCues.Clear();
                coveredRanges.Clear();
                liveTrack = null;
                sessionAllInferredEos = false;
                eosFlushedForGen = 0;
                if (wasActive)
                    subtitleController?.ClearOfflineAsrTrack();
            }
            statusMessage = "已清空离线字幕缓存（释放 " + OfflineAsrRules.FormatByteSize(freed) + "）";
            feedbackSink?.Invoke(statusMessage);
            NotifyStateChanged();
            return freed;
        }

        public void Tick(double nowRealtimeSec, long playbackMs, bool isPlaying)
        {
            if (disposed) return;

            if (modelStoreChangedFromWorker)
            {
                modelStoreChangedFromWorker = false;
                NotifyStateChanged();
            }

            // Resume deferred auto-rebuild as soon as a fresh PlaybackSourceDescriptor for boundFeed arrives.
            if (pendingAutoRebuildOnSourceReady && boundFeed != null)
            {
                var readyDesc = GetValidatedDescriptorForFeed(boundFeed, manager, staleDescriptorAtBindRef);
                if (readyDesc != null)
                {
                    pendingAutoRebuildOnSourceReady = false;
                    staleDescriptorAtBindRef = null;
                    lastConsumedDescriptorRef = readyDesc;
                    boundRawMediaKey = ResolveRawMediaKey(boundFeed, manager, boundSourceUri);
                    boundNormalizedMediaKey = OfflineAsrRules.NormalizeMediaKeyForAsrCache(boundRawMediaKey);
                    RecomputeCacheKey();
                    if (subtitleController != null && subtitleController.Enabled)
                        EnableOfflineAsr(out _);
                }
            }

            if (cacheDirty && flushCacheAtSec > 0.0 && nowRealtimeSec >= flushCacheAtSec)
            {
                FlushCacheIfDirty();
            }

            if (!offlineAsrEnabled || suspendedByGlobalSubtitleOff) return;

            // Continuous translation rolling window during complete-cache playback (P1-10), respecting pause (P1-03)!
            if (servedFromCompleteCache)
            {
                bool wasPlaying = lastClockPlaying;
                lastClockPlaybackMs = playbackMs;
                lastClockPlaying = isPlaying;
                if (!isPlaying)
                {
                    if (wasPlaying)
                    {
                        translator.CancelAll();
                        FlushCacheIfDirty();
                    }
                    return;
                }
                translator.Tick(nowRealtimeSec, generationGuard.SessionGeneration, generationGuard.SeekEpoch);
                if (translator.Config.Mode != OfflineAsrTranslationMode.Off && nowRealtimeSec >= nextCacheTranslateAtSec)
                {
                    nextCacheTranslateAtSec = nowRealtimeSec + CacheTranslationScanIntervalSec;
                    EnqueueMissingTranslationsNearPlayback();
                }
                return;
            }

            translator.Tick(nowRealtimeSec, generationGuard.SessionGeneration, generationGuard.SeekEpoch);

            if (nowRealtimeSec >= nextBudgetCheckAtSec)
            {
                nextBudgetCheckAtSec = nowRealtimeSec + BudgetCheckIntervalSec;
                ReconcileAdaptiveBudget(nowRealtimeSec, playbackMs, isPlaying);
            }

            if (activeBudgetPaused || nativeSessionGen <= 0)
            {
                lastClockPlaybackMs = playbackMs;
                lastClockPlaying = isPlaying;
                return;
            }

            var transition = OfflineAsrRules.EvaluatePlaybackTransition(
                sourceChanged: false,
                explicitSeek: false,
                lastPlaybackMs: lastClockPlaybackMs,
                currentPlaybackMs: playbackMs,
                lookaheadMs: lookaheadMs,
                wasPlaying: lastClockPlaying,
                isPlaying: isPlaying);

            lastClockPlaybackMs = playbackMs;
            lastClockPlaying = isPlaying;

            if (transition == OfflineAsrSessionAction.CancelAndRebuildForSeek)
            {
                HandleSeek(playbackMs);
                return;
            }

            if (transition == OfflineAsrSessionAction.PauseSuspend)
            {
                // Immediate pause cancellation for both native ASR queue and pending translations (P1-03).
                generationGuard.AdvanceSeekEpoch();
                translator.CancelAll();
                NotifyNativePause(nativeSessionGen);
                FlushCacheIfDirty();
                statusMessage = "已暂停前瞻转写";
                NotifyStateChanged();
                return;
            }

            if (nowRealtimeSec >= nextClockSyncAtSec)
            {
                nextClockSyncAtSec = nowRealtimeSec + ClockSyncIntervalSec;
                PushNativeClock(nativeSessionGen, playbackMs, isPlaying);
            }

            if (nowRealtimeSec >= nextPollAtSec)
            {
                nextPollAtSec = nowRealtimeSec + PollIntervalSec;
                PollNativeResultsAndStatus(nowRealtimeSec);
            }
        }

        public void Shutdown()
        {
            if (disposed) return;
            disposed = true;
            FlushCacheIfDirty();
            StopSessionInternal(clearSubtitleTrack: false);
            modelStore.CancelAllDownloads();
            modelStore.StateChanged -= OnModelStoreWorkerChanged;
            translator.CueTranslated -= OnCueTranslated;
            translator.ConfigChanged -= OnTranslatorConfigChanged;
            translator.DegradeNoticeChanged -= NotifyStateChanged;
            if (player != null)
                player.PrimarySeekRequested -= OnPlayerPrimarySeekRequested;
        }

        // ==================== Internal Pipeline Coordination ====================

        void ResetInMemoryMediaState()
        {
            servedFromCompleteCache = false;
            mergedCues.Clear();
            coveredRanges.Clear();
            liveTrack = null;
            detectedSourceLanguage = "";
            activeTranslationLanguage = translator.Config.Mode != OfflineAsrTranslationMode.Off
                ? (translator.Config.TargetLanguage ?? "zh-Hans") : "";
            statusMessage = "";
            lastClockPlaybackMs = -1L;
            lastClockPlaying = false;
            lastStatusSeekEpoch = 0;
            sessionDecodedUpToMs = -1L;
            sessionSegmentStartMs = -1L;
            sessionInferredUpToMs = -1L;
            sessionAllInferredEos = false;
            eosFlushedForGen = 0;
            cacheDirty = false;
            lastCacheSaveFailed = false;
            flushCacheAtSec = -1.0;
        }

        void OnPlayerPrimarySeekRequested(long targetMs)
        {
            if (!offlineAsrEnabled || suspendedByGlobalSubtitleOff) return;
            if (servedFromCompleteCache)
            {
                lastClockPlaybackMs = targetMs < 0L ? 0L : targetMs;
                if (translator.Config.Mode != OfflineAsrTranslationMode.Off)
                {
                    generationGuard.AdvanceSeekEpoch();
                    translator.CancelAll();
                    EnqueueMissingTranslationsNearPlayback();
                }
                return;
            }
            if (activeBudgetPaused)
            {
                lastClockPlaybackMs = targetMs < 0L ? 0L : targetMs;
                return;
            }
            if (nativeSessionGen <= 0) return;
            HandleSeek(targetMs);
        }

        void HandleSeek(long targetMs)
        {
            long safeTarget = targetMs < 0L ? 0L : targetMs;
            // Sync lastClockPlaybackMs immediately so next Tick doesn't double-trigger Seek cancel (P2-04).
            lastClockPlaybackMs = safeTarget;
            generationGuard.AdvanceSeekEpoch();
            translator.CancelAll();
            sessionDecodedUpToMs = -1L;
            sessionSegmentStartMs = Math.Max(0L, safeTarget - OfflineAsrRules.BackfillBehindPlaybackMs);
            sessionInferredUpToMs = sessionSegmentStartMs;
            sessionAllInferredEos = false;

#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.NativeAsrPipeline");
                int nativeEpoch = cls.CallStatic<int>("notifySeek", nativeSessionGen, safeTarget);
                if (nativeEpoch > 0) lastObservedSeekEpoch = nativeEpoch;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OfflineAsr] notifySeek failed: " + ex.GetType().Name);
            }
#else
            lastObservedSeekEpoch = generationGuard.SeekEpoch;
#endif
            statusMessage = "跳转重建前瞻转写…";
            if (translator.Config.Mode != OfflineAsrTranslationMode.Off && mergedCues.Count > 0)
                EnqueueMissingTranslationsNearPlayback();
            NotifyStateChanged();
        }

        OfflineAsrRules.OfflineAsrRuntimeBudget EvaluateRuntimeBudget(OfflineAsrModelManifest manifest)
        {
            var enhance = VideoEnhanceController.Instance;
            var platformId = enhance != null && enhance.PlatformProfile != null
                ? enhance.PlatformProfile.PlatformId
                : HeadsetPlatformId.Quest3;
            bool isPico = platformId == HeadsetPlatformId.PicoSpacePro;
            bool isQuest2OrLower = platformId == HeadsetPlatformId.Quest2 || platformId == HeadsetPlatformId.Unknown;
            bool is3D = player && (player.OnDevice3DActive || player.IsOnDevice3DRequested || player.IsRvmMattingBusyOrActive);
            bool isVfi = enhance != null && enhance.IsNativeVfiRuntimeActive;
            var resMgr = ResolutionManager.Instance;
            bool thermal = resMgr && resMgr.IsThermalThrottled;
            bool high4k60 = player && player.ActiveVideoHeight >= 2160 && player.ActiveVideoFrameRate >= 48f;
            int recThreads = manifest != null ? manifest.RecommendedThreads : OfflineAsrRules.DefaultInferenceThreads;
            return OfflineAsrRules.ResolveAdaptiveBudget(
                isPico, isQuest2OrLower, recThreads, lookaheadMs, is3D, isVfi, thermal, high4k60);
        }

        void ReconcileAdaptiveBudget(double nowRealtimeSec, long playbackMs, bool isPlaying)
        {
            if (!liveAsrRequested) return;
            var manifest = modelStore.FindManifest(selectedModelId);
            if (manifest == null) return;
            var budget = EvaluateRuntimeBudget(manifest);
            activeBudgetNote = budget.DowngradeNote;

            if (budget.ShouldPauseLookahead)
            {
                budgetRecoveryEligibleSinceSec = -1.0;
                if (!activeBudgetPaused)
                {
                    activeBudgetPaused = true;
                    if (nativeSessionGen > 0)
                    {
                        generationGuard.AdvanceSeekEpoch();
                        translator.CancelAll();
                        NotifyNativePause(nativeSessionGen);
                        FlushCacheIfDirty();
                    }
                    statusMessage = string.IsNullOrEmpty(budget.DowngradeNote) ? "高负载暂停离线转写" : budget.DowngradeNote;
                    NotifyStateChanged();
                }
                return;
            }

            if (activeBudgetPaused)
            {
                // Require stable clear dwell before resuming from budget pause to avoid rapid pause/resume thrashing.
                if (budgetRecoveryEligibleSinceSec < 0.0)
                {
                    budgetRecoveryEligibleSinceSec = nowRealtimeSec;
                    return;
                }
                if (nowRealtimeSec - budgetRecoveryEligibleSinceSec < BudgetRecoveryHysteresisSec)
                    return;
                budgetRecoveryEligibleSinceSec = -1.0;
                activeBudgetPaused = false;
                if (nativeSessionGen <= 0)
                {
                    if (!modelStore.IsModelInstalled(selectedModelId) || IsSmbPlayableSource(boundFeed, manager, boundSourceUri))
                    {
                        liveAsrRequested = false;
                        return;
                    }
                    StartSessionInternal();
                    NotifyStateChanged();
                }
                else if (activeBudgetThreads > 0 && budget.Threads != activeBudgetThreads
                    && (budget.Threads < activeBudgetThreads
                        ? nowRealtimeSec >= nextBudgetDowngradeAllowedAtSec
                        : nowRealtimeSec >= nextBudgetUpgradeAllowedAtSec))
                {
                    if (budget.Threads < activeBudgetThreads)
                        nextBudgetDowngradeAllowedAtSec = nowRealtimeSec + BudgetRebuildCooldownSec;
                    else
                        nextBudgetUpgradeAllowedAtSec = nowRealtimeSec + BudgetRebuildCooldownSec;
                    StopSessionInternal(clearSubtitleTrack: false);
                    StartSessionInternal();
                    NotifyStateChanged();
                }
                else
                {
                    lastClockPlaybackMs = playbackMs;
                    lastClockPlaying = isPlaying;
                    sessionSegmentStartMs = Math.Max(0L, playbackMs - OfflineAsrRules.BackfillBehindPlaybackMs);
                    sessionInferredUpToMs = sessionSegmentStartMs;
                    PushNativeClock(nativeSessionGen, playbackMs, isPlaying);
                    statusMessage = isPlaying ? $"恢复离线前瞻转写（{manifest.DisplayName}）" : "已暂停前瞻转写";
                    NotifyStateChanged();
                }
                return;
            }

            if (nativeSessionGen > 0 && activeBudgetThreads > 0 && budget.Threads != activeBudgetThreads)
            {
                bool steppingUp = budget.Threads > activeBudgetThreads;
                if (steppingUp)
                {
                    if (budgetRecoveryEligibleSinceSec < 0.0)
                    {
                        budgetRecoveryEligibleSinceSec = nowRealtimeSec;
                        return;
                    }
                    if (nowRealtimeSec - budgetRecoveryEligibleSinceSec < BudgetRecoveryHysteresisSec)
                        return;
                    if (nowRealtimeSec < nextBudgetUpgradeAllowedAtSec)
                        return;
                    budgetRecoveryEligibleSinceSec = -1.0;
                    nextBudgetUpgradeAllowedAtSec = nowRealtimeSec + BudgetRebuildCooldownSec;
                }
                else
                {
                    // Downgrade applies immediately (not blocked by a recent upgrade rebuild cooldown).
                    budgetRecoveryEligibleSinceSec = -1.0;
                    if (nowRealtimeSec < nextBudgetDowngradeAllowedAtSec)
                        return;
                    nextBudgetDowngradeAllowedAtSec = nowRealtimeSec + BudgetRebuildCooldownSec;
                }
                // Rebuild only the native worker pool at the new thread cap; keep mergedCues & coveredRanges live.
                StopSessionInternal(clearSubtitleTrack: false);
                StartSessionInternal();
                NotifyStateChanged();
            }
            else
            {
                budgetRecoveryEligibleSinceSec = -1.0;
            }
        }

        bool StartSessionInternal()
        {
            var manifest = modelStore.FindManifest(selectedModelId);
            if (manifest == null) return false;
            var budget = EvaluateRuntimeBudget(manifest);
            activeBudgetNote = budget.DowngradeNote;
            if (budget.ShouldPauseLookahead)
            {
                activeBudgetPaused = true;
                activeBudgetThreads = 0;
                statusMessage = string.IsNullOrEmpty(budget.DowngradeNote) ? "高负载暂停离线转写" : budget.DowngradeNote;
                return true;
            }
            activeBudgetPaused = false;
            string modelDir = modelStore.GetModelDirectory(manifest.ModelId);
            var activeDesc = GetValidatedDescriptorForFeed(boundFeed, manager, staleDescriptorAtBindRef);
            if (activeDesc != null) lastConsumedDescriptorRef = activeDesc;
            if (!ResolveAudioSource(boundFeed, manager, boundSourceUri, staleDescriptorAtBindRef,
                    out string audioUrl, out string headersJson, out string scopeOrigin, out bool strictOrigin, out string sourceErr))
            {
                StopSessionInternal(clearSubtitleTrack: true);
                offlineAsrEnabled = false;
                servedFromCompleteCache = false;
                statusMessage = string.IsNullOrEmpty(sourceErr) ? "当前片源不支持独立音频前瞻解码" : sourceErr;
                feedbackSink?.Invoke(statusMessage);
                return false;
            }

            int gen = generationGuard.BeginSession(boundNormalizedMediaKey);
            lastObservedSeekEpoch = generationGuard.SeekEpoch;
            long initialPos = player ? Math.Max(0L, player.EffectivePositionMs) : 0L;
            long durationMs = player ? Math.Max(0L, player.currentTrackedDurationMs) : 0L;
            int threads = budget.Threads;
            int effectiveLookaheadMs = budget.LookaheadMs;
            activeBudgetThreads = threads;

            lastClockPlaybackMs = initialPos;
            lastClockPlaying = player && player.IsPlaying.Value;
            lastStatusSeekEpoch = 0;
            sessionSegmentStartMs = Math.Max(0L, initialPos - OfflineAsrRules.BackfillBehindPlaybackMs);
            sessionInferredUpToMs = sessionSegmentStartMs;
            sessionAllInferredEos = false;
            eosFlushedForGen = 0;

#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var cls = new AndroidJavaClass("com.abplayer.xr.NativeAsrPipeline");
                nativeSessionGen = cls.CallStatic<int>(
                    "startSessionScoped",
                    activity,
                    audioUrl,
                    headersJson,
                    scopeOrigin,
                    strictOrigin,
                    (int)manifest.EngineKind,
                    modelDir,
                    "auto",
                    initialPos,
                    durationMs,
                    effectiveLookaheadMs,
                    threads);
                if (nativeSessionGen <= 0)
                {
                    StopSessionInternal(clearSubtitleTrack: true);
                    offlineAsrEnabled = false;
                    servedFromCompleteCache = false;
                    statusMessage = "离线音频前瞻启动失败";
                    feedbackSink?.Invoke(statusMessage);
                    return false;
                }
                lastObservedSeekEpoch = 0;
                string budgetTag = string.IsNullOrEmpty(activeBudgetNote) ? "" : $" · {activeBudgetNote}";
                statusMessage = $"离线前瞻转写中（{manifest.DisplayName}）{budgetTag}";
                return true;
            }
            catch (Exception ex)
            {
                StopSessionInternal(clearSubtitleTrack: true);
                offlineAsrEnabled = false;
                servedFromCompleteCache = false;
                statusMessage = "离线转写桥接不可用：" + ex.GetType().Name;
                feedbackSink?.Invoke(statusMessage);
                return false;
            }
#else
            nativeSessionGen = gen;
            statusMessage = "离线前瞻待命（仅 Android XR 真机执行原生推理）";
            return true;
#endif
        }

        void StopSessionInternal(bool clearSubtitleTrack)
        {
            generationGuard.CancelSession();
            translator.CancelAll();
            if (nativeSessionGen > 0)
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                try
                {
                    using var cls = new AndroidJavaClass("com.abplayer.xr.NativeAsrPipeline");
                    cls.CallStatic("stopSession");
                }
                catch { }
#endif
                nativeSessionGen = 0;
            }
            lastObservedSeekEpoch = 0;
            activeBudgetThreads = 0;
            activeBudgetPaused = false;
            budgetRecoveryEligibleSinceSec = -1.0;
            activeBudgetNote = "";
            if (clearSubtitleTrack && subtitleController != null)
            {
                subtitleController.ClearOfflineAsrTrack();
            }
        }

        void NotifyNativePause(int gen)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (gen <= 0) return;
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.NativeAsrPipeline");
                int epoch = cls.CallStatic<int>("notifyPause", gen);
                if (epoch > 0) lastObservedSeekEpoch = epoch;
            }
            catch { }
#endif
        }

        void PushNativeClock(int gen, long playbackMs, bool isPlaying)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (gen <= 0) return;
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.NativeAsrPipeline");
                cls.CallStatic("updatePlaybackClock", gen, Math.Max(0L, playbackMs), isPlaying);
            }
            catch { }
#endif
        }

        void PollNativeResultsAndStatus(double nowRealtimeSec)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (nativeSessionGen <= 0) return;
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.NativeAsrPipeline");
                // Atomic single-lock snapshot prevents observing allInferredEos=true before the final cue arrives (P1-05).
                string snapJson = cls.CallStatic<string>("pollSnapshotJson", nativeSessionGen);
                if (string.IsNullOrEmpty(snapJson)) return;
                var snap = JObject.Parse(snapJson);
                if (snap["cues"] is JArray cuesArr && cuesArr.Count > 0)
                    HandleNativeCuesArray(cuesArr, nowRealtimeSec);
                if (snap["status"] is JObject statusObj)
                    HandleNativeStatusObject(statusObj);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OfflineAsr] poll error: " + ex.GetType().Name);
            }
#endif
        }

        void HandleNativeStatusObject(JObject obj)
        {
            if (obj == null) return;
            try
            {
                int statusGen = (int?)obj["generation"] ?? 0;
                if (statusGen != nativeSessionGen) return;

                int statusEpoch = (int?)obj["seekEpoch"] ?? 0;
                string st = (string)obj["state"] ?? "";
                string err = (string)obj["error"] ?? "";
                long decMs = (long?)obj["decodedUpToMs"] ?? -1L;
                long segStartMs = (long?)obj["inferredSegmentStartMs"] ?? sessionSegmentStartMs;
                long infMs = (long?)obj["inferredUpToMs"] ?? -1L;
                bool allInfEos = (bool?)obj["allInferredEos"] ?? false;
                bool thermal = (bool?)obj["thermalThrottled"] ?? false;

                if (decMs > sessionDecodedUpToMs) sessionDecodedUpToMs = decMs;

                // Fail fast & restore pre-ASR primary track cleanly on any terminal runtime/init error (P0-01 / P1-B).
                if (st == "runtime_missing")
                {
                    StopSessionInternal(clearSubtitleTrack: true);
                    offlineAsrEnabled = false;
                    servedFromCompleteCache = false;
                    statusMessage = "离线识别运行时不可用（请确认安装包已包含 sherpa-onnx 运行时库）";
                    feedbackSink?.Invoke(statusMessage);
                    NotifyStateChanged();
                    return;
                }

                // Fail fast if recognizer init failed; verify disk SHA-256 asynchronously off Unity main thread (New P1 / P1-14 / P2).
                if (st == "model_init_failed")
                {
                    string failedModelId = selectedModelId;
                    StopSessionInternal(clearSubtitleTrack: true);
                    offlineAsrEnabled = false;
                    servedFromCompleteCache = false;
                    statusMessage = "离线识别模型初始化失败，正在后台复检模型完整性…";
                    feedbackSink?.Invoke(statusMessage);
                    NotifyStateChanged();
                    Task.Run(() =>
                    {
                        try { modelStore.VerifyInstalledModelIntegrity(failedModelId, out _); }
                        catch { }
                    });
                    return;
                }

                // Synchronize coverage segment origin from Java's true seek/resume decode start so paused gaps
                // are NEVER stitched into false contiguous coverage (P1-A).
                if ((statusEpoch > 0 && statusEpoch != lastStatusSeekEpoch) || segStartMs != sessionSegmentStartMs)
                {
                    lastStatusSeekEpoch = statusEpoch;
                    sessionSegmentStartMs = Math.Max(0L, segStartMs);
                    sessionInferredUpToMs = sessionSegmentStartMs;
                }

                // Advance coveredRanges strictly from CONFIRMED inference watermark (P1-05).
                if (infMs > sessionInferredUpToMs && sessionSegmentStartMs >= 0L)
                {
                    long rangeStart = sessionInferredUpToMs >= 0L ? sessionInferredUpToMs : sessionSegmentStartMs;
                    if (infMs > rangeStart)
                    {
                        coveredRanges.Add(new OfflineAsrTimeRange(rangeStart, infMs));
                        var merged = OfflineAsrRules.MergeCoveredRanges(coveredRanges, OfflineAsrRules.DefaultCoverageGapToleranceMs);
                        coveredRanges.Clear();
                        coveredRanges.AddRange(merged);
                    }
                    sessionInferredUpToMs = infMs;
                }

                string nextStatus;
                if (st == "unsupported")
                {
                    StopSessionInternal(clearSubtitleTrack: true);
                    offlineAsrEnabled = false;
                    servedFromCompleteCache = false;
                    nextStatus = "当前流媒体格式暂不支持独立音频前瞻";
                }
                else if (st == "error")
                {
                    StopSessionInternal(clearSubtitleTrack: true);
                    offlineAsrEnabled = false;
                    servedFromCompleteCache = false;
                    nextStatus = string.IsNullOrEmpty(err) ? "离线前瞻解码异常" : "离线转写异常：" + err;
                }
                else if (st == "paused")
                {
                    nextStatus = "已暂停前瞻转写";
                }
                else if (st == "eos" && allInfEos)
                {
                    sessionAllInferredEos = true;
                    if (mergedCues.Count == 0)
                    {
                        eosFlushedForGen = nativeSessionGen;
                        nextStatus = "离线转写已完成（未检测到有效语音）";
                    }
                    else
                    {
                        if (eosFlushedForGen != nativeSessionGen)
                        {
                            eosFlushedForGen = nativeSessionGen;
                            cacheDirty = true;
                            lastCacheSaveFailed = !FlushCacheIfDirty();
                        }
                        string trDoneNote = !string.IsNullOrEmpty(translator.LastDegradeNotice)
                            ? " · " + translator.LastDegradeNotice
                            : (translator.Config.Mode != OfflineAsrTranslationMode.Off ? " · 实时翻译开" : "");
                        nextStatus = !lastCacheSaveFailed
                            ? $"离线转写已完成（{mergedCues.Count} 句，已缓存）{trDoneNote}"
                            : $"离线转写已完成（{mergedCues.Count} 句，缓存写入失败）{trDoneNote}";
                    }
                }
                else
                {
                    string aheadTag = decMs >= 0L && lastClockPlaybackMs >= 0L
                        ? $"超前 {Math.Max(0, (int)((decMs - lastClockPlaybackMs) / 1000L))}s"
                        : "前瞻解码中";
                    string trNote = !string.IsNullOrEmpty(translator.LastDegradeNotice)
                        ? " · " + translator.LastDegradeNotice
                        : (translator.Config.Mode != OfflineAsrTranslationMode.Off ? " · 实时翻译开" : "");
                    string thermalNote = !string.IsNullOrEmpty(activeBudgetNote)
                        ? " · " + activeBudgetNote
                        : (thermal ? " · 温控降载" : "");
                    nextStatus = $"离线转写 · {aheadTag} · {mergedCues.Count} 句{trNote}{thermalNote}";
                }

                if (!string.Equals(nextStatus, statusMessage, StringComparison.Ordinal))
                {
                    statusMessage = nextStatus;
                    NotifyStateChanged();
                }
            }
            catch { }
        }

        void HandleNativeCuesArray(JArray arr, double nowRealtimeSec)
        {
            if (arr == null || arr.Count == 0) return;

            var incoming = new List<ParsedSubtitleCue>();
            for (int i = 0; i < arr.Count; i++)
            {
                if (!(arr[i] is JObject row)) continue;
                int rowGen = (int?)row["gen"] ?? 0;
                int rowEpoch = (int?)row["seekEpoch"] ?? 0;
                if (rowGen != nativeSessionGen) continue;
                if (lastObservedSeekEpoch > 0 && rowEpoch < lastObservedSeekEpoch) continue;
                if (rowEpoch > lastObservedSeekEpoch) lastObservedSeekEpoch = rowEpoch;

                long startMs = (long?)row["startMs"] ?? -1L;
                long endMs = (long?)row["endMs"] ?? -1L;
                string rawLang = (string)row["lang"] ?? "";
                string rawText = (string)row["text"] ?? "";
                if (startMs < 0L || endMs <= startMs || string.IsNullOrWhiteSpace(rawText)) continue;

                string clean = OfflineAsrRules.SanitizeAsrTranscript(rawText, out string tagLang);
                if (string.IsNullOrEmpty(clean)) continue;

                string lang = OfflineAsrRules.NormalizeAsrLanguageCode(!string.IsNullOrEmpty(tagLang) ? tagLang : rawLang);
                if (!string.IsNullOrEmpty(lang)) detectedSourceLanguage = lang;

                var split = OfflineAsrRules.SplitUtteranceToSubtitleCues(clean, startMs, endMs);
                for (int k = 0; k < split.Count; k++)
                    incoming.Add(split[k]);
            }

            if (incoming.Count == 0) return;

            var updated = OfflineAsrRules.MergeIncrementalCues(mergedCues, incoming);
            mergedCues.Clear();
            mergedCues.AddRange(updated);

            PushLiveTrackToSubtitleController(statusMessage, silent: true);
            MarkCacheDirty(immediate: false, nowRealtimeSec: nowRealtimeSec);

            if (translator.Config.Mode != OfflineAsrTranslationMode.Off)
            {
                for (int i = 0; i < incoming.Count; i++)
                {
                    translator.Enqueue(
                        generationGuard.SessionGeneration,
                        generationGuard.SeekEpoch,
                        incoming[i].Id,
                        incoming[i].Text,
                        detectedSourceLanguage);
                }
            }
            NotifyStateChanged();
        }

        void OnCueTranslated(int gen, int seekEpoch, int cfgVer, string cueId, string translatedText, string targetLang)
        {
            if (!generationGuard.Accepts(gen, seekEpoch, boundNormalizedMediaKey)) return;
            if (cfgVer != translator.ConfigVersion || translator.Config.Mode == OfflineAsrTranslationMode.Off) return;
            if (!string.Equals(targetLang, translator.Config.TargetLanguage, StringComparison.OrdinalIgnoreCase)) return;
            if (string.IsNullOrEmpty(cueId) || string.IsNullOrWhiteSpace(translatedText)) return;

            activeTranslationLanguage = targetLang;
            bool updatedAny = false;
            for (int i = 0; i < mergedCues.Count; i++)
            {
                if (!string.Equals(mergedCues[i].Id, cueId, StringComparison.Ordinal)) continue;
                mergedCues[i] = OfflineAsrRules.ApplyTranslationOrFallback(mergedCues[i], translatedText, translationSucceeded: true);
                updatedAny = true;
                break;
            }
            if (!updatedAny) return;

            if (liveTrack != null)
            {
                liveTrack.TranslationLanguage = targetLang ?? "";
                liveTrack.Kind = "bilingual";
                for (int i = 0; i < liveTrack.Cues.Count; i++)
                {
                    if (!string.Equals(liveTrack.Cues[i].Id, cueId, StringComparison.Ordinal)) continue;
                    liveTrack.Cues[i].Translation = translatedText.Trim();
                    break;
                }
                liveTrack.RebuildIndex();
                subtitleController?.RefreshOfflineAsrTrackVisuals(statusMessage);
            }

            MarkCacheDirty(immediate: false);
            NotifyStateChanged();
        }

        void EnqueueMissingTranslationsNearPlayback()
        {
            if (translator.Config.Mode == OfflineAsrTranslationMode.Off || mergedCues.Count == 0) return;
            long pos = player ? Math.Max(0L, player.EffectivePositionMs) : 0L;
            long windowEnd = pos + lookaheadMs + 5000L;
            for (int i = 0; i < mergedCues.Count; i++)
            {
                var cue = mergedCues[i];
                if (cue.EndMs < pos - 1500L) continue;
                if (cue.StartMs > windowEnd) break;
                if (!string.IsNullOrEmpty(cue.Translation)) continue;
                translator.Enqueue(
                    generationGuard.SessionGeneration,
                    generationGuard.SeekEpoch,
                    cue.Id,
                    cue.Text,
                    detectedSourceLanguage);
            }
        }

        void PushLiveTrackToSubtitleController(string summary, bool silent)
        {
            if (subtitleController == null) return;
            bool showTrans = translator.Config.Mode != OfflineAsrTranslationMode.Off
                && string.Equals(activeTranslationLanguage, translator.Config.TargetLanguage, StringComparison.OrdinalIgnoreCase);

            if (liveTrack == null)
            {
                liveTrack = new SubtitleTrack
                {
                    Id = "offline-asr:" + selectedModelId,
                    SourceId = boundCacheKey,
                    Kind = "offline_asr",
                    Language = string.IsNullOrEmpty(detectedSourceLanguage) ? "auto" : detectedSourceLanguage,
                    Label = "离线语音字幕"
                };
            }

            liveTrack.Language = string.IsNullOrEmpty(detectedSourceLanguage) ? liveTrack.Language : detectedSourceLanguage;
            bool hasTrans = false;
            liveTrack.Cues.Clear();
            for (int i = 0; i < mergedCues.Count; i++)
            {
                var c = mergedCues[i];
                string tr = showTrans ? (c.Translation ?? "") : "";
                if (!string.IsNullOrEmpty(tr)) hasTrans = true;
                liveTrack.Cues.Add(new SubtitleCue
                {
                    Id = c.Id,
                    StartMs = c.StartMs,
                    EndMs = c.EndMs,
                    Text = c.Text,
                    Translation = tr
                });
            }
            liveTrack.Kind = hasTrans ? "bilingual" : "offline_asr";
            liveTrack.TranslationLanguage = hasTrans ? (translator.Config.TargetLanguage ?? "") : "";
            liveTrack.RebuildIndex();

            subtitleController.ApplyOfflineAsrTrack(liveTrack, summary, silent);
        }

        bool TryHydrateFromCache(out bool isComplete)
        {
            isComplete = false;
            if (string.IsNullOrEmpty(boundCacheKey)) return false;
            if (!cacheStore.TryLoadValidated(boundCacheKey, boundNormalizedMediaKey, selectedModelId, out var doc) ||
                doc == null || doc.Cues.Count == 0)
                return false;

            mergedCues.Clear();
            bool keepCachedTranslations = translator.Config.Mode != OfflineAsrTranslationMode.Off
                && !string.IsNullOrEmpty(doc.TranslationLanguage)
                && string.Equals(doc.TranslationLanguage, translator.Config.TargetLanguage, StringComparison.OrdinalIgnoreCase);

            bool repairedLegacyCache = false;
            string inferredFromCues = "";
            for (int i = 0; i < doc.Cues.Count; i++)
            {
                var src = doc.Cues[i];
                string cleanText = OfflineAsrRules.SanitizeAsrTranscript(src.Text, out string cueLang);
                if (string.IsNullOrEmpty(cleanText))
                {
                    repairedLegacyCache = true;
                    continue;
                }
                if (string.IsNullOrEmpty(inferredFromCues) && !string.IsNullOrEmpty(cueLang))
                    inferredFromCues = cueLang;
                string rawTr = keepCachedTranslations ? (src.Translation ?? "") : "";
                string cleanTr = string.IsNullOrEmpty(rawTr)
                    ? ""
                    : OfflineAsrRules.SanitizeAsrTranscript(rawTr, out _);
                if (!string.Equals(cleanText, src.Text, StringComparison.Ordinal)
                    || !string.Equals(cleanTr, rawTr, StringComparison.Ordinal))
                    repairedLegacyCache = true;
                mergedCues.Add(new ParsedSubtitleCue
                {
                    Ordinal = src.Ordinal,
                    Id = src.Id,
                    StartMs = src.StartMs,
                    EndMs = src.EndMs,
                    Text = cleanText,
                    Translation = cleanTr
                });
            }
            coveredRanges.Clear();
            if (doc.CoveredRanges != null) coveredRanges.AddRange(doc.CoveredRanges);
            string normalizedDocLang = OfflineAsrRules.NormalizeAsrLanguageCode(doc.SourceLanguage);
            detectedSourceLanguage = !string.IsNullOrEmpty(normalizedDocLang)
                ? normalizedDocLang
                : OfflineAsrRules.NormalizeAsrLanguageCode(inferredFromCues);
            if (!string.Equals(detectedSourceLanguage, doc.SourceLanguage ?? "", StringComparison.Ordinal))
                repairedLegacyCache = true;
            if (repairedLegacyCache && mergedCues.Count > 0)
                cacheDirty = true;
            activeTranslationLanguage = keepCachedTranslations ? doc.TranslationLanguage : (translator.Config.TargetLanguage ?? "");
            isComplete = doc.Complete;
            return true;
        }

        void MarkCacheDirty(bool immediate, double nowRealtimeSec = -1.0)
        {
            if (string.IsNullOrEmpty(boundCacheKey) || mergedCues.Count == 0) return;
            cacheDirty = true;
            if (immediate)
            {
                FlushCacheIfDirty();
                return;
            }
            double now = nowRealtimeSec >= 0.0 ? nowRealtimeSec : Time.realtimeSinceStartupAsDouble;
            if (flushCacheAtSec < 0.0)
                flushCacheAtSec = now + CacheFlushDebounceSec;
        }

        bool FlushCacheIfDirty()
        {
            if (!cacheDirty || string.IsNullOrEmpty(boundCacheKey) || mergedCues.Count == 0)
            {
                cacheDirty = false;
                flushCacheAtSec = -1.0;
                return true;
            }
            cacheDirty = false;
            flushCacheAtSec = -1.0;

            long durMs = player ? Math.Max(0L, player.currentTrackedDurationMs) : 0L;
            var merged = OfflineAsrRules.MergeCoveredRanges(coveredRanges, OfflineAsrRules.DefaultCoverageGapToleranceMs);
            bool coverageComplete = merged.Count > 0 &&
                (durMs > 0L && OfflineAsrRules.IsRangeCovered(merged, 0L, Math.Max(1L, durMs - OfflineAsrRules.DefaultCoverageGapToleranceMs)));
            bool complete = servedFromCompleteCache || (sessionAllInferredEos && coverageComplete);

            var doc = new OfflineAsrCacheDocument
            {
                CacheKey = boundCacheKey,
                NormalizedMediaKey = boundNormalizedMediaKey,
                ModelId = selectedModelId,
                SourceLanguage = detectedSourceLanguage ?? "",
                TranslationLanguage = translator.Config.Mode != OfflineAsrTranslationMode.Off
                    ? (activeTranslationLanguage ?? translator.Config.TargetLanguage ?? "") : "",
                DurationMs = durMs,
                Complete = complete,
                CoveredRanges = merged,
                Cues = new List<ParsedSubtitleCue>(mergedCues)
            };
            return cacheStore.Save(doc);
        }

        void RecomputeCacheKey()
        {
            boundCacheKey = OfflineAsrRules.BuildMediaCacheKey(boundRawMediaKey, selectedModelId, "auto");
        }

        static string ResolveRawMediaKey(Feed feed, VideoPlayerManager mgr, string sourceUri)
        {
            // For AVM feeds, include LibraryId to match VideoPlayerManager.CurrentPerVideoMediaKey and prevent cross-library collisions (P1-07).
            int avmMovieId = feed != null
                ? (feed.avmMovieId > 0 ? feed.avmMovieId : (feed.catalogMedia?.MovieId ?? 0))
                : 0;
            if (avmMovieId > 0)
            {
                string libId = !string.IsNullOrEmpty(feed.catalogMedia?.LibraryId)
                    ? feed.catalogMedia.LibraryId
                    : (PlayerApp.GetNetworkManager()?.avmOrigin ?? "");
                int fileId = (mgr && mgr.CurrentFileId > 0)
                    ? mgr.CurrentFileId
                    : (feed.avmFileId > 0 ? feed.avmFileId : (feed.catalogMedia?.FileId ?? 0));
                if (fileId > 0)
                    return "avm:" + libId + ":" + avmMovieId.ToString(CultureInfo.InvariantCulture) + ":" + fileId.ToString(CultureInfo.InvariantCulture);
            }
            var desc = mgr?.ActiveSourceDescriptor ?? feed?.sourceDescriptor;
            if (desc != null && !string.IsNullOrWhiteSpace(desc.ContentKey))
            {
                string key = desc.ContentKey.Trim();
                if (desc.Cid > 0L && key.IndexOf(desc.Cid.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) < 0)
                    key += ":cid:" + desc.Cid.ToString(CultureInfo.InvariantCulture);
                else if (desc.AvmFileId > 0 && key.IndexOf(desc.AvmFileId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) < 0)
                    key += ":file:" + desc.AvmFileId.ToString(CultureInfo.InvariantCulture);
                else if (desc.PartPage > 1)
                    key += ":p:" + desc.PartPage.ToString(CultureInfo.InvariantCulture);
                return key;
            }
            if (feed != null && feed.bilibiliCid > 0L)
            {
                long cid = mgr && mgr.CurrentPartCid > 0L ? mgr.CurrentPartCid : feed.bilibiliCid;
                return "bili:" + cid.ToString(CultureInfo.InvariantCulture);
            }
            if (!string.IsNullOrWhiteSpace(sourceUri)) return sourceUri.Trim();
            if (!string.IsNullOrWhiteSpace(feed?.catalogMedia?.Uri)) return feed.catalogMedia.Uri.Trim();
            string ctrlKey = PlaybackControlsController.Instance?.CurrentMediaKey;
            if (!string.IsNullOrWhiteSpace(ctrlKey)) return ctrlKey.Trim();
            return feed?.uuid ?? "";
        }

        static PlaybackSourceDescriptor GetValidatedDescriptorForFeed(
            Feed feed,
            VideoPlayerManager mgr,
            PlaybackSourceDescriptor staleRef)
        {
            if (feed?.sourceDescriptor != null)
            {
                if (staleRef != null && ReferenceEquals(feed.sourceDescriptor, staleRef))
                    return null;
                return feed.sourceDescriptor;
            }
            var mgrDesc = mgr?.ActiveSourceDescriptor;
            if (mgrDesc == null) return null;
            if (staleRef != null && ReferenceEquals(mgrDesc, staleRef)) return null;
            if (mgr.CurrentPlayingFeed != null && feed != null && !ReferenceEquals(mgr.CurrentPlayingFeed, feed))
                return null;
            return mgrDesc;
        }

        static bool IsResolverBackedCatalogSource(Feed feed, string sourceUri)
        {
            if (feed == null) return false;
            if (feed.avmMovieId > 0) return true;
            string src = feed.catalogMedia?.Source ?? "";
            if (string.Equals(src, "bilibili", StringComparison.OrdinalIgnoreCase)
                || string.Equals(src, "emby", StringComparison.OrdinalIgnoreCase)
                || string.Equals(src, RemoteMediaRules.CloudDriveSourceId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            string u = (sourceUri ?? "").TrimStart();
            if (u.StartsWith("avm://", StringComparison.OrdinalIgnoreCase)
                || u.StartsWith("emby://", StringComparison.OrdinalIgnoreCase)
                || u.StartsWith("cloud://", StringComparison.OrdinalIgnoreCase)
                || u.StartsWith("https://www.bilibili.com/", StringComparison.OrdinalIgnoreCase)
                || u.StartsWith("http://www.bilibili.com/", StringComparison.OrdinalIgnoreCase)
                || u.StartsWith("https://b23.tv/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        static bool IsDirectlyPlayableSourceUri(string sourceUri)
        {
            if (string.IsNullOrWhiteSpace(sourceUri)) return false;
            string s = sourceUri.TrimStart();
            if (s.StartsWith("https://www.bilibili.com/", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("http://www.bilibili.com/", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("https://b23.tv/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("/", StringComparison.Ordinal);
        }

        static bool ResolveAudioSource(
            Feed feed,
            VideoPlayerManager mgr,
            string sourceUri,
            PlaybackSourceDescriptor staleRef,
            out string audioUrl,
            out string headersJson,
            out string scopeOrigin,
            out bool strictOrigin,
            out string error)
        {
            audioUrl = "";
            headersJson = "{}";
            scopeOrigin = "";
            strictOrigin = false;
            error = "";

            // Prefer validated descriptor for this exact feed/part so stale descriptors never leak across switches.
            var desc = GetValidatedDescriptorForFeed(feed, mgr, staleRef);
            if (IsSmbPlayableSource(feed, mgr, sourceUri))
            {
                error = "局域网 SMB 片源暂不支持端侧离线转写，请使用内封或外挂字幕";
                return false;
            }
            if (desc != null && desc.IsBilibiliLive)
            {
                error = "直播流暂不支持离线音频前瞻";
                return false;
            }

            if (desc?.AudioTrack?.Urls != null)
            {
                for (int i = 0; i < desc.AudioTrack.Urls.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(desc.AudioTrack.Urls[i]))
                    {
                        audioUrl = desc.AudioTrack.Urls[i].Trim();
                        BuildFilteredHeaders(audioUrl, desc.AudioTrack.Headers, desc.AudioTrack.HeaderScopeOrigin,
                            desc.AudioTrack.StrictOriginHeaders, out headersJson, out scopeOrigin, out strictOrigin);
                        return true;
                    }
                }
            }

            if (desc?.VideoTrack?.Urls != null)
            {
                for (int i = 0; i < desc.VideoTrack.Urls.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(desc.VideoTrack.Urls[i]))
                    {
                        audioUrl = desc.VideoTrack.Urls[i].Trim();
                        BuildFilteredHeaders(audioUrl, desc.VideoTrack.Headers, desc.VideoTrack.HeaderScopeOrigin,
                            desc.VideoTrack.StrictOriginHeaders, out headersJson, out scopeOrigin, out strictOrigin);
                        return true;
                    }
                }
            }

            if (desc?.DurlSegments != null && desc.DurlSegments.Count > 0)
            {
                if (desc.DurlSegments.Count > 1)
                {
                    error = "多段 DURL 片源暂不支持离线音频前瞻";
                    return false;
                }
                var seg = desc.DurlSegments[0];
                if (seg?.Urls != null)
                {
                    for (int i = 0; i < seg.Urls.Count; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(seg.Urls[i]))
                        {
                            audioUrl = seg.Urls[i].Trim();
                            BuildFilteredHeaders(audioUrl, seg.Headers, seg.HeaderScopeOrigin,
                                seg.StrictOriginHeaders, out headersJson, out scopeOrigin, out strictOrigin);
                            return true;
                        }
                    }
                }
            }

            if (!IsResolverBackedCatalogSource(feed, sourceUri) && IsDirectlyPlayableSourceUri(sourceUri))
            {
                audioUrl = sourceUri.Trim();
                return true;
            }

            error = "当前片源尚未解析出可解码的音频流";
            return false;
        }

        static bool IsSmbPlayableSource(Feed feed, VideoPlayerManager mgr, string sourceUri)
        {
            var desc = mgr?.ActiveSourceDescriptor ?? feed?.sourceDescriptor;
            if (desc != null && string.Equals(desc.Source, "smb", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(sourceUri) &&
                sourceUri.TrimStart().StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
                return true;
            if (desc?.AudioTrack?.Urls != null)
            {
                for (int i = 0; i < desc.AudioTrack.Urls.Count; i++)
                {
                    var u = desc.AudioTrack.Urls[i];
                    if (!string.IsNullOrWhiteSpace(u) && u.TrimStart().StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            if (desc?.VideoTrack?.Urls != null)
            {
                for (int i = 0; i < desc.VideoTrack.Urls.Count; i++)
                {
                    var u = desc.VideoTrack.Urls[i];
                    if (!string.IsNullOrWhiteSpace(u) && u.TrimStart().StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        static void BuildFilteredHeaders(
            string targetUrl,
            IReadOnlyDictionary<string, string> rawHeaders,
            string headerScopeOrigin,
            bool strictOriginHeaders,
            out string headersJson,
            out string outScopeOrigin,
            out bool outStrictOrigin)
        {
            outScopeOrigin = DualSubtitleRules.ResolveAuthorizedHeaderOrigin(headerScopeOrigin, targetUrl);
            outStrictOrigin = strictOriginHeaders;
            var obj = new JObject();
            if (rawHeaders != null)
            {
                foreach (var kv in rawHeaders)
                {
                    if (kv.Value == null || PlaybackSourceDescriptor.IsForbiddenHeader(kv.Key)) continue;
                    string key = kv.Key.Trim();
                    if (strictOriginHeaders && !DualSubtitleRules.ShouldAttachSubtitleHeader(targetUrl, outScopeOrigin, key))
                        continue;
                    obj[key] = kv.Value.Replace("\r", "").Replace("\n", "").Replace("\0", "");
                }
            }
            headersJson = obj.ToString(Formatting.None);
        }

        void NotifyStateChanged()
        {
            try { StateChanged?.Invoke(); }
            catch { }
        }
    }
}
