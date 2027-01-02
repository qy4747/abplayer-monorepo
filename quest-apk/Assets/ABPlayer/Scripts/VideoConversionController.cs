using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using ABPlayer.Models;
using UnityEngine;

namespace ABPlayer
{
    public partial class VideoPlayerManager
    {
        string originalUrl;
        PlaybackSourceDescriptor originalDescriptor;
        bool HasOriginal2DSource => (originalDescriptor?.HasVideo == true &&
            originalDescriptor.PrimaryVideoUrl != CurrentPlayingFeed?.spatialCache?.Hls) ||
            (!string.IsNullOrEmpty(originalUrl) && originalUrl != CurrentPlayingFeed?.spatialCache?.Hls);
        bool stereo, converting, switching;
        string conversionMessage="";
        Coroutine monitor;
        bool canJumpToStereoFromStart;
        void ClearJumpStartHint() { canJumpToStereoFromStart = false; }
        public bool IsOnDevice3DActive => plugin && (plugin.OnDevice3DActive || plugin.IsOnDevice3DRequested);
        public bool IsOnDevice3DWarming => plugin && plugin.IsOnDevice3DRequested && !plugin.OnDevice3DActive;
        public PlaybackDisplayMode CurrentDisplayMode
        {
            get
            {
                if (!inFeed || CurrentPlayingFeed == null || !plugin) return PlaybackDisplayMode.Flat2D;
                return PresentedMode switch {
                    DepthMode.Device => PlaybackDisplayMode.OnDevice3D,
                    DepthMode.Pc => PlaybackDisplayMode.PcRtx3D,
                    DepthMode.Native => PlaybackDisplayMode.NativeStereo,
                    _ => PlaybackDisplayMode.Flat2D
                };
            }
        }
        public bool DisplaysStereo => inFeed && CurrentPlayingFeed != null && plugin &&
            Presentation.ButtonOn;
        public MyVulkanSurfacePlugin.VideoProjection CurrentProjection =>
            plugin ? plugin.Projection : MyVulkanSurfacePlugin.VideoProjection.Flat;
        public int CurrentDisplayStereoLayout => !plugin || PresentedMode == DepthMode.PcSingleEye ? 0 : plugin.StereoLayout;
        public bool IsPcRealtimePlayback => stereoFromConvertedTrack && (RealtimeTrack || CurrentPlayingFeed?.spatialCache?.Full != true);
        public string TopBarModeLabel()
        {
            var proj = CurrentProjection;
            if (proj == MyVulkanSurfacePlugin.VideoProjection.Flat && plugin && plugin.OnDevice3DActive)
                return "端侧 3D";
            int layout = CurrentDisplayStereoLayout;
            if (proj == MyVulkanSurfacePlugin.VideoProjection.Equirect180)
                return layout != 0 ? "VR180 3D" : "VR180 2D";
            if (proj == MyVulkanSurfacePlugin.VideoProjection.Equirect360)
                return layout != 0 ? "VR360 3D" : "VR360 2D";
            if (layout != 0 && stereoFromConvertedTrack)
                return IsPcRealtimePlayback ? "电脑实时 3D" : "缓存 3D";
            return layout == 2 ? "3D OU" : layout == 1 ? "3D" : "2D";
        }
        public string FormatShortLabel()
        {
            var proj = CurrentProjection;
            if (proj == MyVulkanSurfacePlugin.VideoProjection.Flat && plugin && plugin.OnDevice3DActive)
                return "端侧 3D";
            int layout = CurrentDisplayStereoLayout;
            if (proj == MyVulkanSurfacePlugin.VideoProjection.Equirect180)
                return layout == 2 ? "180 OU" : layout == 1 ? "VR180 3D" : "VR180";
            if (proj == MyVulkanSurfacePlugin.VideoProjection.Equirect360)
                return layout == 2 ? "360 OU" : layout == 1 ? "VR360 3D" : "VR360";
            if (layout != 0 && stereoFromConvertedTrack)
                return IsPcRealtimePlayback ? "电脑实时 3D" : "缓存 3D";
            return layout == 2 ? "3D OU" : layout == 1 ? "3D" : "2D";
        }
        public void SetManualProjection(MyVulkanSurfacePlugin.VideoProjection projection, bool enterSphereIfPanorama = true)
        {
            if (!plugin) return;
            bool? nextPreferFlat = projection == MyVulkanSurfacePlugin.VideoProjection.Flat
                ? (bool?)true
                : (enterSphereIfPanorama ? (bool?)false : null);
            stereoOverrideState.SetSessionProjection((int)projection, nextPreferFlat);
            if (projection != MyVulkanSurfacePlugin.VideoProjection.Flat)
            {
                ClearLocalConversion();
                depthPending = false;
                if (IsOnDevice3DActive) plugin.ForceAbortOnDevice3D();
            }
            if (projection == MyVulkanSurfacePlugin.VideoProjection.Flat)
            {
                PreferFlatPreviewForCurrentFeed = true;
                attemptedGeneration = -1;
            }
            else if (enterSphereIfPanorama)
                PreferFlatPreviewForCurrentFeed = false;
            if (CurrentPlayingFeed != null)
                CurrentPlayingFeed.view_type = projection == MyVulkanSurfacePlugin.VideoProjection.Equirect360 ? "360"
                    : projection == MyVulkanSurfacePlugin.VideoProjection.Equirect180 ? "VR180" : "flat";
            Relighted.SetCurrentVideoSupportsFloorProjection(projection == MyVulkanSurfacePlugin.VideoProjection.Flat);
            plugin.SetProjection(projection);
            var pano = PlayerApp.GetPanoModeController();
            pano?.SyncProjectionUI(projection);
            if (projection == MyVulkanSurfacePlugin.VideoProjection.Flat)
                pano?.TryExitPanoMode();
            else if (enterSphereIfPanorama && pano && !plugin.IsPanoMode.Value)
                pano.EnterPanoMode();
            PersistCurrentManualStereoOverride();
        }
        public void SetPanoramicView(bool sphere)
        {
            if (!plugin) return;
            PreferFlatPreviewForCurrentFeed = !sphere;
            stereoOverrideState.SetSessionPreferFlat(!sphere);
            var pano = PlayerApp.GetPanoModeController();
            if (sphere)
            {
                if (plugin.Projection == MyVulkanSurfacePlugin.VideoProjection.Flat)
                    SetManualProjection(MyVulkanSurfacePlugin.VideoProjection.Equirect180, enterSphereIfPanorama: true);
                else if (pano && !plugin.IsPanoMode.Value)
                    pano.EnterPanoMode();
            }
            else
            {
                pano?.TryExitPanoMode(preferFlatPreview: true);
            }
        }
        public void SetManualStereoLayout(int layout)
        {
            if (!plugin || !inFeed) return;
            layout = Mathf.Clamp(layout, 0, 2);
            var action = layout == 0 ? PlaybackEvent.FormatMono :
                layout == 2 ? PlaybackEvent.FormatOu : PlaybackEvent.FormatSbs;
            var result = PlaybackDecision.Decide(Input(stereoFromConvertedTrack), action, ReadPreference);
            manualFormat = result.State.Manual;
            stereoOverrideState.SetSessionLayout(layout, result.State.Manual, eyesSwapped: false);
            ClearLocalConversion();
            if (IsOnDevice3DActive) plugin.ForceAbortOnDevice3D();
            depthPending = false;
            attemptedGeneration = -1;
            if (stereoFromConvertedTrack && layout == 0)
            {
                if (!HasOriginal2DSource) SetConvertedEye(result.Mode == DepthMode.PcSingleEye);
                else if (result.Mode == DepthMode.Pc)
                {
                    plugin.SetStereoLayout(Layout(CurrentPlayingFeed.spatialCache.Layout));
                    SetConvertedEye(false);
                }
                else SwitchDirectlyTo2D(result.TargetMs / 1000d);
                return;
            }
            stereo = CurrentPlayingFeed.startStereo = layout != 0;
            CurrentPlayingFeed.stereo_mode = layout == 1 ? "sbs" : layout == 2 ? "tb" : "mono";
            plugin.SetNativeEyeFlatten(0f);
            plugin.SetStereoEyeSwap(false);
            plugin.SetStereoLayout(layout);
            PersistCurrentManualStereoOverride();
            plugin.NotifyFormatChanged();
        }

        public void SetManualStereoEyeSwap(bool swapped)
        {
            if (!plugin || !inFeed || plugin.StereoLayout == 0 || IsOnDevice3DActive) return;
            stereoOverrideState.SetSessionEyesSwapped(swapped);
            plugin.SetStereoEyeSwap(swapped);
            PersistCurrentManualStereoOverride();
            plugin.NotifyFormatChanged();
        }

        void SetConvertedEye(bool flatten)
        {
            plugin.SetNativeEyeFlatten(flatten ? 1f : 0f);
            stereo = CurrentPlayingFeed.startStereo = !flatten;
            plugin.NotifyFormatChanged();
            if (flatten) topBar?.ShowFeedback("此片没有 2D 源，当前显示单眼画面", 2.5f);
        }

        public bool IsConverting => converting;
        public bool IsSwitching => switching;
        public SpatialCacheItem CurrentLiveCache => LiveCache();
        public bool CanUsePcRtx3DForCurrentFeed
        {
            get
            {
                if (!OrdinaryFlat || CurrentPlayingFeed.isExternalLaunch ||
                    CurrentPlayingFeed.catalogMedia == null) return false;
                var media = CurrentPlayingFeed.catalogMedia;
                if ((media.Source != "local" && media.Source != "bilibili") ||
                    string.IsNullOrWhiteSpace(media.Uri) || media.Uri.StartsWith("spatial:", StringComparison.Ordinal)) return false;
                if (CurrentPlayingFeed.sourceDescriptor != null && !CurrentPlayingFeed.sourceDescriptor.AllowPcRtx3D)
                    return false;
                var resolver = PlaybackSourceResolverRegistry.Current;
                if (resolver != null)
                    return resolver.Capabilities != null && resolver.Capabilities.CanUseRtx3D;
                var net = PlayerApp.GetNetworkManager();
                return net != null && !string.IsNullOrWhiteSpace(net.spatialOrigin);
            }
        }
        public bool IsOnDevice3DBlockedByResolution => plugin && plugin.IsOnDevice3DResolutionUnsupported;
        internal bool IsOnDevice3DBlockedByDv5 => plugin && plugin.IsDv5Active;
        public bool CanUseOnDevice3DForCurrentFeed =>
            OrdinaryFlat && HasCurrentFrame && !resolving && !switching &&
            !stereoFromConvertedTrack && plugin.StereoLayout == 0 && !IsOnDevice3DBlockedByResolution &&
            !plugin.IsOnDevice3DExiting && !plugin.IsDv5Active &&
            RvmMattingRules.CanEnableOnDevice3D(plugin.CurrentChromaKeyMode, plugin.IsRvmMattingBusyOrActive);
        public bool IsNativeStereoMedia => IsCurrentMediaNative && manualFormat != ManualFormat.Mono;
        public bool IsCalibrationDemoActive => inFeed && CurrentPlayingFeed != null && CurrentPlayingFeed.isCalibrationDemo;
        Coroutine calibrationAutoEnable;
        public bool SetOnDevice3DEnabled(bool enabled)
        {
            if (!OrdinaryFlat || (enabled ? !CanUseOnDevice3DForCurrentFeed || IsOnDevice3DActive : !IsOnDevice3DActive))
                return false;
            ButtonDecision(Input(false));
#if ABPLAYER_PICO
            if (enabled) plugin.EnsureLoadingHudAttached().FirstEnable(PlaybackLoadingHud.Badge.Stereo);
#endif
            return RequestDevice(enabled);
        }

        bool RequestDevice(bool enabled)
        {
            if (!plugin) return false;
            if (enabled)
            {
                if (!CanUseOnDevice3DForCurrentFeed || IsOnDevice3DActive) return false;
                attemptedGeneration = pendingDepthGeneration = DecoderGeneration;
                depthPending = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                DepthRequests++;
#endif
                bool ok = plugin.RequestOnDevice3D(true);
                if (!ok)
                {
                    DepthInitializationFailed();
                    return false;
                }
                conversionMessage = "";
                RefreshPlaybackState();
                return true;
            }
            if (!OrdinaryFlat || !IsOnDevice3DActive) return false;
            bool wasWarming = IsOnDevice3DWarming;
            ClearLocalConversion();
            depthPending = false;
            plugin.RequestOnDevice3D(false);
            if (wasWarming) topBar?.ShowFeedback("已取消端侧 3D", 2f);
            conversionMessage = "";
            RefreshPlaybackState();
            return true;
        }
        public bool ToggleOnDevice3D() => SetOnDevice3DEnabled(!IsOnDevice3DActive);
        public bool RequestPcRtx3D()
        {
            if (!CanUsePcRtx3DForCurrentFeed || !HasCurrentFrame || resolving || switching || stereo)
                return false;
#if ABPLAYER_PICO
            plugin.EnsureLoadingHudAttached().FirstEnable(PlaybackLoadingHud.Badge.Stereo);
#endif
            var item = LiveCache();
            if (!IsOnDevice3DActive) ButtonDecision(Input(UsableFull(item)));
            if (UsableFull(item) || HasCoverage(item, plugin.EffectivePositionMs))
            {
                if (!BeginPcSwitch(item)) PcFailed();
            }
            else if (CanRestart(item)) AskRestart(item);
            else if (item?.Active == true || converting)
            {
                if (!converting || monitor == null)
                {
                    if (item != null && !item.Full && observedCache?.Spatial != null)
                        StartCoroutine(observedCache.Spatial.Focus(item));
                    MonitorJob(item);
                }
                topBar?.ShowFeedback(ConversionMessage, 2f);
            }
            else EnqueuePcRtxConversion(CurrentPlayingFeed.catalogMedia);
            if (!switching && !IsOnDevice3DActive && CanUseOnDevice3DForCurrentFeed)
                RequestDevice(true);
            return true;
        }
        public bool ShouldShowDepthButton => inFeed && CurrentPlayingFeed != null;
        public bool ShouldShowFormatButton => CurrentPlayingFeed != null;
        public bool ShouldShowUpgradePcButton =>
            OrdinaryFlat && CanUsePcRtx3DForCurrentFeed && !stereoFromConvertedTrack &&
            (IsOnDevice3DActive || IsOnDevice3DBlockedByResolution || (Flat3DEnabled && (converting || switching || depthFailed)));
        public string ExplainDepthUnavailableReason()
        {
            if (!IsFlatPlayback) return "VR180 / 360 视频不支持 2.5D";
            if (!OrdinaryFlat) return "SBS / OU 已按双眼格式播放，无法开启 2.5D";
            if (resolving)
                return "正在切换画质，请稍候…";
            if (switching)
                return "正在切换画面模式，请稍候…";
            if (IsOnDevice3DWarming)
                return "正在开启端侧 3D · 点击取消";
            if (IsOnDevice3DBlockedByResolution)
                return "8K 视频开销过大，暂不支持端侧实时 3D（请切至 4K 及以下）";
            if (IsOnDevice3DBlockedByDv5)
                return "杜比视界 Profile 5 暂不支持端侧 3D";
            if (plugin && plugin.IsRvmMattingBusyOrActive)
                return "AI 人像抠像开启时暂不支持端侧 3D";
            if (plugin && !ChromaKeyRules.CanEnableOnDevice3D(plugin.CurrentChromaKeyMode))
                return "抠像透视开启时暂不支持端侧 3D";
            if (converting)
                return "电脑实时 3D 正在准备中，就绪后可点击切换";
            if (plugin && (plugin.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat || plugin.IsPanoMode.Value))
                return "全景视频暂不支持端侧 3D";
            return "等待视频画面就绪…";
        }
        public bool CanChangeDepth => OrdinaryFlat && !switching && !resolving &&
            (HasCurrentFrame || (stereoFromConvertedTrack && HasOriginal2DSource && plugin.PlaybackError != null)) &&
            (IsOnDevice3DActive || stereo || (!IsOnDevice3DBlockedByResolution && !IsOnDevice3DBlockedByDv5));
        public bool CanUpgradePcDepth => OrdinaryFlat && CanUsePcRtx3DForCurrentFeed && HasCurrentFrame &&
            !switching && !resolving && !stereo;
        internal CatalogMedia ResolvePartScopedMedia(CatalogMedia media, PlaybackPartInfo targetEpisode = null)
        {
            if (media == null) return null;
            if (!string.Equals(media.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
                return media;
            string partUri = null;
            if (targetEpisode?.EpisodeId > 0)
                partUri = targetEpisode.Url;
            else if (onlineParts != null && onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count &&
                onlineParts[onlinePartIndex] != null && onlineParts[onlinePartIndex].EpisodeId > 0)
            {
                partUri = "https://www.bilibili.com/bangumi/play/ep" + onlineParts[onlinePartIndex].EpisodeId;
            }
            else if (originalDescriptor?.BilibiliEpisodeId > 0)
                partUri = "https://www.bilibili.com/bangumi/play/ep" + originalDescriptor.BilibiliEpisodeId;
            else if (onlinePartIndex >= 0 || originalDescriptor?.PartPage > 0 || CurrentPlayingFeed?.requestedPart > 0)
            {
                string source = !string.IsNullOrEmpty(originalDescriptor?.Bvid) ? originalDescriptor.Bvid : media.Uri;
                partUri = CatalogMedia.CanonicalBilibiliUri(source, CurrentPartPage);
            }
            if (string.IsNullOrEmpty(partUri) || string.Equals(partUri, media.Uri, StringComparison.Ordinal))
                return media;
            return new CatalogMedia
            {
                Source = media.Source,
                Uri = partUri,
                BilibiliCid = targetEpisode?.Cid ?? CurrentPartCid,
                BilibiliDescription = media.BilibiliDescription,
                BilibiliStats = media.BilibiliStats?.Clone(),
                Title = media.Title,
                Author = media.Author,
                AuthorMid = media.AuthorMid,
                Cover = media.Cover,
                Avatar = media.Avatar,
                Layout = media.Layout,
                Projection = media.Projection,
                Duration = media.Duration,
                Native = media.Native
            };
        }

        MediaCatalogRepository observedCache;
        static bool InLibrary(SpatialCacheItem item, NetworkManager.AvmPlayback plan) =>
            item != null && (string.IsNullOrEmpty(plan?.LibraryId) || item.LibraryId == plan.LibraryId);

        void InvalidateMissingCache()
        {
            var feed = CurrentPlayingFeed;
            if (feed?.spatialCache == null || observedCache.FindJob(feed.spatialCache.Id) != null) return;
            feed.spatialCache = null;
            ClearLocalConversion();
            if (refresh2D == null)
            {
                switching = false;
                plugin?.CancelSecondaryTrack();
                if (stereoFromConvertedTrack && HasOriginal2DSource && plugin && !resolving)
                    PcFailed();
            }
        }

        SpatialCacheItem LiveCache()
        {
            var media = CurrentPlayingFeed?.catalogMedia;
            var repo = PlayerApp.GetNetworkManager()?.Catalog;
            if (media == null || repo == null) return CurrentPlayingFeed?.spatialCache;
            var latest = CurrentPlayingFeed.spatialCache;
            SpatialCacheItem Fresh(SpatialCacheItem listed) =>
                listed != null && latest?.Id == listed.Id && listed.State != "error" && !listed.Full &&
                (latest.Full || latest.Buffered > listed.Buffered || latest.Realtime && !listed.Realtime) ? latest : listed;
            if (CurrentPlayingFeed.avmMovieId > 0 && ticket != null && ticket.Parts.Count > 0)
            {
                var part = ticket.CurrentPart;
                var selected = repo.FindForPart(media, part?.Id ?? 0, ticket.Index, ticket.Parts.Count);
                return InLibrary(selected, ticket) ? Fresh(selected) : null;
            }
            var scoped = ResolvePartScopedMedia(media);
            return Fresh(repo.Find(scoped));
        }
        // One lookup of the current (library, movie, part, preset) per toolbar refresh.
        // Keep this local to the refresh: a late decoder callback can change state in the same frame.
        internal readonly struct DepthToolbarState
        {
            public readonly bool Stereo, CanChange, CanUsePc, Converting, Switching, Warming, CloseGuard;
            public readonly string Label, Message;
#if !ABPLAYER_PICO
            public readonly bool ShowUpgradePc, CanUpgradePc, PcReady;
            public readonly string UpgradePcLabel;
#endif
            public readonly SpatialCacheItem Live;
            internal DepthToolbarState(VideoPlayerManager owner)
            {
                Stereo = owner.DisplaysStereo;
                CanChange = owner.CanChangeDepth;
                CanUsePc = owner.CanUsePcRtx3DForCurrentFeed;
                Converting = owner.converting;
                Switching = owner.switching;
                Warming = owner.IsOnDevice3DWarming;
                CloseGuard = owner.InCloseGuard;
                Live = (Converting || CanUsePc || owner.IsOnDevice3DActive || CloseGuard) ? owner.LiveCache() : null;
                bool secondaryValid = owner.plugin && owner.plugin.SecondaryReady &&
                    (Live == null || (owner.PreparedFor(Live) && HasCoverage(Live, owner.plugin.EffectivePositionMs)));
#if !ABPLAYER_PICO
                ShowUpgradePc = owner.ShouldShowUpgradePcButton;
                CanUpgradePc = owner.CanUpgradePcDepth;
                bool hasPcReady = ShowUpgradePc && owner.plugin &&
                    (secondaryValid || owner.UsableFull(Live) || HasCoverage(Live, owner.plugin.EffectivePositionMs));
                PcReady = hasPcReady && !Switching;
                UpgradePcLabel = owner.FormatUpgradePcLabel(Live, secondaryValid);
#endif
                Label = owner.DepthLabel(Stereo, CanUsePc, Warming, CloseGuard, Live);
                Message = owner.DepthMessage(Stereo, Warming, CloseGuard, Live, secondaryValid);
            }
        }
        public string ConversionLabel => DepthLabel(DisplaysStereo, CanUsePcRtx3DForCurrentFeed,
            IsOnDevice3DWarming, InCloseGuard, LiveCache());
        string DepthLabel(bool displaysStereo, bool pc, bool warming, bool guard, SpatialCacheItem live) =>
            !OrdinaryFlat ? "2.5D 不可用" :
            switching ? "切换中" :
            warming ? "取消开启" :
            displaysStereo ? "切回 2D" :
            IsOnDevice3DBlockedByResolution ? "8K 暂不支持 3D" :
            IsOnDevice3DBlockedByDv5 ? "P5 暂不支持 3D" :
            "端侧 3D";
#if !ABPLAYER_PICO
        string FormatUpgradePcLabel(SpatialCacheItem live, bool secondaryValid)
        {
            if (switching) return "切换中…";
            if (secondaryValid) return "切换 PC 3D";
            if (canJumpToStereoFromStart && !stereo) return "从头 PC 3D";
            if (converting)
            {
                if (live != null && !live.DownloadDone)
                {
                    int dlPct = Mathf.Clamp(Mathf.FloorToInt(live.DownloadProgress * 100f), 0, 99);
                    return dlPct > 0 ? $"PC 下载 {dlPct}%" : "PC 下载中";
                }
                if (live != null && live.State == "queued") return "PC 排队中";
                int pct = live != null ? Mathf.Clamp(Mathf.FloorToInt(live.Progress * 100f), 0, 99) : 0;
                return pct > 0 ? $"PC 3D {pct}%" : "PC 准备中";
            }
            return "升级 PC 3D";
        }
#endif
        public string ConversionMessage
        {
            get
            {
                var live = LiveCache();
                bool secondaryValid = plugin && plugin.SecondaryReady &&
                    (live == null || (PreparedFor(live) && HasCoverage(live, plugin.EffectivePositionMs)));
                return DepthMessage(DisplaysStereo, IsOnDevice3DWarming, InCloseGuard, live, secondaryValid);
            }
        }
        string DepthMessage(bool displaysStereo, bool warming, bool guard, SpatialCacheItem live, bool secondaryValid)
        {
            if (!plugin) return "";
            if (!string.IsNullOrEmpty(plugin.PlaybackError)) return plugin.PlaybackError;
            if (!plugin.HasFrame) return "";
            if (warming) return "正在开启端侧 3D · 点击取消";
            if (originalDescriptor?.IsBilibiliLive == true) return "直播中";
            if (!plugin.CanSeek)
            {
                if (CurrentPlayingFeed?.isExternalLaunch == true || (!stereo && !displaysStereo && !converting && CurrentPlayingFeed?.spatialCache == null))
                    return "当前流不支持拖动";
                return CurrentPlayingFeed?.catalogMedia == null ? "暂不可跳转  ·  电脑实时 3D 准备中" :
                    "暂不可跳转  ·  电脑实时 3D 准备中，切回 2D 可拖动";
            }
            if (!string.IsNullOrEmpty(conversionMessage)) return conversionMessage;
            if (switching) return "";
#if ABPLAYER_PICO
            if (IsOnDevice3DActive && secondaryValid)
                return live?.Full == true ? "缓存 3D 已就绪 · 在「格式 → 立体与 3D」切换" : "电脑实时 3D 已就绪 · 在「格式 → 立体与 3D」切换";
            if (canJumpToStereoFromStart && !stereo) return "电脑实时 3D 前段已就绪 · 在「格式 → 立体与 3D」从头播放";
#else
            if (IsOnDevice3DActive && secondaryValid)
                return live?.Full == true ? "缓存 3D 已就绪 · 点击「切换 PC 3D」切换" : "电脑实时 3D 已就绪 · 点击「切换 PC 3D」切换";
            if (canJumpToStereoFromStart && !stereo) return "电脑实时 3D 前段已就绪 · 点击「从头 PC 3D」从头切 3D";
#endif
            if (converting)
            {
                if (live != null && !live.DownloadDone)
                {
                    int dlPct = Mathf.Clamp(Mathf.FloorToInt(live.DownloadProgress * 100f), 0, 99);
                    return dlPct > 0 ? $"电脑正在下载原片 {dlPct}%…" : "电脑正在下载原片…";
                }
                if (live != null && live.State == "queued") return "电脑 3D 排队等待中…";
                int pct = live != null ? Mathf.Clamp(Mathf.FloorToInt(live.Progress * 100f), 0, 99) : 0;
                return pct > 0 ? $"电脑实时 3D 转换中 {pct}%" : "电脑实时 3D 准备中…";
            }
            return "";
        }
        readonly List<CatalogMedia> activePlaylist = new();
        int activePlaylistIndex = -1;
        CatalogBrowseState sequentialSource;
        int sequentialGeneration;
        bool pendingNext;
        bool randomStreamActive;
        readonly List<CatalogMedia> randomHistory = new();
        int randomHistoryCursor = -1;
        readonly HashSet<string> randomSeenKeys = new(StringComparer.Ordinal);
        readonly Dictionary<int, int> randomTagCounts = new();
        ShortWatchHistory randomWatchHistory;
        CatalogMedia pendingShortDisplay;
        float shortPreloadAt = -1f;
        CatalogMedia pendingRandomNextMedia, pendingRandomPrevMedia;
        CatalogBrowseState randomSourceState;
        string preloadMediaKey, preloadQualityKey;
        int preloadPartPage;
        bool preloadInFlight;
        float preloadStartedAt, preloadResolvedAt;
        PlaybackSourceDescriptor preloadedDescriptor;
        Coroutine preloadCoroutine;
        enum PreloadReason { Short, End, Swipe }
        PreloadReason preloadReason;
        float nextPreloadCheck;
        bool HasNextOnlinePart => !HasAvmParts && onlinePartIndex >= 0 && onlinePartIndex + 1 < onlineParts.Count &&
            onlineParts[onlinePartIndex].PgcSection == onlineParts[onlinePartIndex + 1].PgcSection;

        public IReadOnlyList<CatalogMedia> ActivePlaylist => activePlaylist;
        public int ActivePlaylistIndex => activePlaylistIndex;
        public bool IsRandomStreamMode => randomStreamActive;
        public int RandomHistoryCount => randomHistory.Count;
        public int RandomHistoryCursor => randomHistoryCursor;
        public string PreloadedAdjacentMediaKey => preloadMediaKey;
        public bool HasPreloadedAdjacentDescriptor => preloadedDescriptor != null && string.IsNullOrEmpty(preloadedDescriptor.Error) && preloadedDescriptor.HasVideo;
        bool IsPanoramicPlayback => plugin && (plugin.IsPanoMode.Value || plugin.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat);
        public bool CanSwitchAdjacentMedia => inFeed && !IsPanoramicPlayback &&
            (TryPeekAdjacentPart(1, out _, out _, out _) ||
             TryPeekAdjacentPart(-1, out _, out _, out _) ||
             (activePlaylist.Count > 1 && (randomStreamActive || activePlaylistIndex >= 0)) ||
             CanLoadNextPage);

        bool TryPeekAdjacentPart(int direction, out int targetPartIndex, out string targetLabel, out string boundaryHint)
        {
            targetPartIndex = -1;
            targetLabel = null;
            boundaryHint = null;
            if (!PreferPartSwitchForCurrentFeed || !inFeed || direction == 0 || IsPanoramicPlayback || randomStreamActive)
                return false;
            if (HasAvmParts && ticket.Parts.Count > 1)
            {
                int cur = pendingPartIndex >= 0 && pendingPartIndex < ticket.Parts.Count ? pendingPartIndex : ticket.Index;
                if (!TaskPlaylistRules.TryStepPartIndex(ticket.Parts.Count, cur, direction, null, out targetPartIndex, out boundaryHint))
                    return false;
                targetLabel = FormatPartLabel(targetPartIndex);
                return true;
            }
            if (!HasAvmParts && onlineParts.Count > 1)
            {
                int cur = pendingPartIndex >= 0 && pendingPartIndex < onlineParts.Count ? pendingPartIndex : onlinePartIndex;
                if (!TaskPlaylistRules.TryStepPartIndex(
                        onlineParts.Count, cur, direction,
                        (a, b) => onlineParts[a].PgcSection == onlineParts[b].PgcSection,
                        out targetPartIndex, out boundaryHint))
                    return false;
                targetLabel = FormatOnlinePartLabel(onlineParts[targetPartIndex], targetPartIndex);
                return true;
            }
            return false;
        }

        bool HasSequentialSource => sequentialSource != null && sequentialSource.Generation == sequentialGeneration &&
            inFeed && !randomStreamActive && activePlaylistIndex >= 0 &&
            CurrentPlayingFeed?.catalogMedia?.Source == ExternalSourceRules.SourceId;
        bool CanLoadNextPage => HasSequentialSource && activePlaylistIndex == activePlaylist.Count - 1 &&
            !string.IsNullOrEmpty(sequentialSource.Next);

        internal void OnExternalPageAppended(CatalogBrowseState state, int added)
        {
            if (state != sequentialSource || !HasSequentialSource) return;
            // The catalog already deduplicated these cards. Never pre-resolve a playback session.
            int previousCount = activePlaylist.Count;
            for (int i = state.Items.Count - added; i < state.Items.Count; i++)
                if (state.Items[i].ExternalAuthorChannel == null) activePlaylist.Add(state.Items[i]);
            if (!pendingNext) return;
            pendingNext = false;
            if (activePlaylist.Count > previousCount) SwitchAdjacentMedia(1);
            else topBar?.ShowFeedback(string.IsNullOrEmpty(state.Next) ? TaskPlaylistRules.LastItemBoundaryHint :
                "暂未加载到新视频，请稍后再滑动重试", 2.5f);
        }

        void ResetRandomStreamState()
        {
            randomStreamActive = false;
            randomSourceState = null;
            randomHistory.Clear();
            randomHistoryCursor = -1;
            randomSeenKeys.Clear();
            randomTagCounts.Clear();
            randomWatchHistory = null;
            pendingShortDisplay = null;
            shortPreloadAt = -1f;
            pendingRandomNextMedia = null;
            pendingRandomPrevMedia = null;
        }

        void ClearAdjacentPreload(bool consumed = false)
        {
            if (!consumed && plugin) plugin.CancelAdjacentPreload();
            if (preloadCoroutine != null)
            {
                StopCoroutine(preloadCoroutine);
                preloadCoroutine = null;
            }
            preloadMediaKey = null;
            preloadQualityKey = null;
            preloadPartPage = 0;
            preloadInFlight = false;
            preloadStartedAt = preloadResolvedAt = 0f;
            preloadedDescriptor = null;
            preloadReason = default;
        }

        public void CancelAdjacentSwipePreview()
        {
            if (preloadReason == PreloadReason.Swipe) ClearAdjacentPreload();
            if (MediaIdentityKey(pendingRandomNextMedia) != preloadMediaKey) pendingRandomNextMedia = null;
            pendingRandomPrevMedia = null;
        }

        void MarkRandomSeen(CatalogMedia media)
        {
            randomSeenKeys.Add(media.Key);
            randomTagCounts.TryGetValue(media.ShortTag, out int used);
            randomTagCounts[media.ShortTag] = used + 1;
        }

        static string MediaIdentityKey(CatalogMedia media) =>
            media == null ? "" : (!string.IsNullOrEmpty(media.CanonicalKey) ? media.CanonicalKey : (media.Key ?? ""));

        CatalogMedia PickRandomUnseenMedia(CatalogMedia exclude, Predicate<CatalogMedia> eligible = null)
        {
            var pick = randomWatchHistory.Pick(activePlaylist, randomHistory[randomHistoryCursor],
                exclude, randomSeenKeys, randomTagCounts, eligible);
            if (pick != null && randomSourceState?.Loading == true &&
                (randomSeenKeys.Contains(pick.Key) || randomWatchHistory.Seen(pick))) return null;
            return pick;
        }

        void MaybeExpandRandomPoolInBackground()
        {
            if (!randomStreamActive || randomSourceState == null || randomSourceState.Generation != sequentialGeneration || randomSourceState.Loading ||
                string.IsNullOrEmpty(randomSourceState.Next)) return;
            int unseen = 0;
            foreach (var item in activePlaylist)
                if (!randomSeenKeys.Contains(item.Key) && !randomWatchHistory.Seen(item) && ++unseen > 20) return;
            CatalogHomeView.Instance?.RequestMoreBilibili(randomSourceState);
        }

        // A grid append may already be in flight when playback starts. Only the grid owns its cursor.
        internal void OnBilibiliPageAppended(CatalogBrowseState state, int added)
        {
            if (!inFeed || state != (randomStreamActive ? randomSourceState : sequentialSource) ||
                state.Generation != sequentialGeneration || CurrentPlayingFeed?.catalogMedia?.Source != "bilibili") return;
            for (int i = state.Items.Count - added; i < state.Items.Count; i++)
                if (string.IsNullOrEmpty(state.Items[i].Group)) activePlaylist.Add(state.Items[i]);
            if (randomStreamActive && added > 0) MaybeExpandRandomPoolInBackground();
        }

        void RememberDisplayedShort()
        {
            if (pendingShortDisplay == null || !HasCurrentFrame || resolving || plugin.resumeTransitionActive) return;
            if (randomWatchHistory.Remember(pendingShortDisplay))
            {
                resumePrefsDirty = true;
                pendingPrefsFlushAt = Time.realtimeSinceStartupAsDouble + .55;
            }
            pendingShortDisplay = null;
            shortPreloadAt = Time.unscaledTime + .65f;
        }

        void TickAdjacentPreload()
        {
            if (resolving || reachedEnd || !plugin) return;
            if (randomStreamActive) RememberDisplayedShort();
            float now = Time.unscaledTime;
            if (now < nextPreloadCheck) return;
            nextPreloadCheck = now + .35f;
            if (preloadMediaKey != null && (preloadQualityKey != plugin.CurrentQualityKey ||
                (!preloadInFlight && !FreshPreload) || suspended != Suspension.None ||
                switching || IsPanoramicPlayback || plugin.PlaybackError != null))
                ClearAdjacentPreload();
            if (preloadReason == PreloadReason.Swipe || !HasCurrentFrame || !playIntent || switching ||
                suspended != Suspension.None || plugin.resumeTransitionActive || IsPanoramicPlayback) return;

            // Use the same end policy as OnPartEnded. A swipe owns the slot until release.
            var feed = CurrentPlayingFeed;
            long remaining = plugin.currentTrackedDurationMs - plugin.PositionMs;
            bool nearEnd = plugin.currentTrackedDurationMs > 0 && remaining >= 0 && remaining <= 15_000 * plugin.PlaybackSpeed;
            if (nearEnd && SupportsEndMode(feed) && feed.catalogMedia?.Source == "bilibili" &&
                EndMode != PlaybackEndMode.Repeat && (HasNextOnlinePart || EndMode == PlaybackEndMode.Next))
            {
                if (HasNextOnlinePart)
                {
                    var part = onlineParts[onlinePartIndex + 1];
                    var target = part.EpisodeId > 0 ? ResolvePartScopedMedia(feed.catalogMedia, part) : feed.catalogMedia;
                    int page = part.EpisodeId > 0 ? 0 : part.Page > 0 ? part.Page : onlinePartIndex + 2;
                    PreloadOnlineTarget(target, page, feed.uuid, PreloadReason.End, nextPart: true);
                }
                else if (TryPeekContinuation(out var next, out _))
                    PreloadOnlineTarget(next, 0, next.Key, PreloadReason.End);
                return;
            }
            if (preloadReason == PreloadReason.End) ClearAdjacentPreload();
#if ABPLAYER_PICO
            if (originalDescriptor?.Douyin is { } dy && CatalogHomeView.Instance?.DouyinLayout == true)
            {
                if (dy.PreloadAt == 0) dy.PreloadAt = now + .65f;
                if (dy.PreloadAt > 0 && now >= dy.PreloadAt && !preloadInFlight &&
                    TryPeekAdjacentTarget(1, out var adjacent, out _))
                {
                    PreloadOnlineTarget(adjacent, 0, adjacent.Key, PreloadReason.Short);
                    dy.PreloadAt = -1;
                }
                return;
            }
#endif
            if (!randomStreamActive || shortPreloadAt < 0f || now < shortPreloadAt) return;
            shortPreloadAt = -1f;
            if (pendingRandomPrevMedia == null && !preloadInFlight && TryPeekAdjacentTarget(1, out var random, out _))
                PreloadOnlineTarget(random, 0, random.Key, PreloadReason.Short);
        }

        public bool TryPeekAdjacentTarget(int direction, out CatalogMedia target, out string boundaryHint)
        {
            target = null;
            boundaryHint = null;
            if (!inFeed || direction == 0 || IsPanoramicPlayback) return false;
            if (direction > 0 && CanLoadNextPage)
            {
                boundaryHint = sequentialSource.Loading ? "正在加载下一条…" : "松手加载下一条";
                return false;
            }
            if (activePlaylist.Count <= 1 || (!randomStreamActive && activePlaylistIndex < 0))
            {
                boundaryHint = TaskPlaylistRules.SingleItemBoundaryHint;
                return false;
            }
            int step = direction > 0 ? 1 : -1;
            if (!randomStreamActive)
            {
                if (!TaskPlaylistRules.TryStepIndex(activePlaylist.Count, activePlaylistIndex, step, out int nextIndex, out boundaryHint))
                    return false;
                target = activePlaylist[nextIndex];
                return target != null;
            }

            string currentKey = MediaIdentityKey(CurrentPlayingFeed?.catalogMedia);
            if (step > 0)
            {
                if (randomHistoryCursor + 1 < randomHistory.Count)
                {
                    target = randomHistory[randomHistoryCursor + 1];
                }
                else
                {
                    if (pendingRandomNextMedia == null || MediaIdentityKey(pendingRandomNextMedia) == currentKey)
                        pendingRandomNextMedia = PickRandomUnseenMedia(pendingRandomPrevMedia);
                    target = pendingRandomNextMedia;
                }
            }
            else
            {
                if (randomHistoryCursor > 0)
                {
                    target = randomHistory[randomHistoryCursor - 1];
                }
                else
                {
                    if (pendingRandomPrevMedia == null || MediaIdentityKey(pendingRandomPrevMedia) == currentKey)
                        pendingRandomPrevMedia = PickRandomUnseenMedia(pendingRandomNextMedia);
                    target = pendingRandomPrevMedia;
                }
            }
            if (target == null && randomSourceState?.Loading == true) boundaryHint = "正在加载更多短视频…";
            return target != null;
        }

        public bool TryPeekAdjacentNavigation(
            int direction,
            out bool isPartStep,
            out string partLabel,
            out CatalogMedia target,
            out string boundaryHint)
        {
            isPartStep = false;
            partLabel = null;
            target = null;
            boundaryHint = null;
            if (TryPeekAdjacentPart(direction, out _, out partLabel, out string partBoundaryHint))
            {
                isPartStep = true;
                return true;
            }
            if (TryPeekAdjacentTarget(direction, out target, out boundaryHint))
                return true;
            if (!string.IsNullOrEmpty(partBoundaryHint))
                boundaryHint = partBoundaryHint;
            return false;
        }

        public void PreloadAdjacentMedia(int direction)
        {
            if (TryPeekAdjacentPart(direction, out int nextPartIdx, out _, out _))
            {
                var feed = CurrentPlayingFeed;
                if (!HasAvmParts && feed?.catalogMedia?.Source == "bilibili" &&
                    nextPartIdx >= 0 && nextPartIdx < onlineParts.Count)
                {
                    var part = onlineParts[nextPartIdx];
                    var partTarget = part.EpisodeId > 0 ? ResolvePartScopedMedia(feed.catalogMedia, part) : feed.catalogMedia;
                    int page = part.EpisodeId > 0 ? 0 : (part.Page > 0 ? part.Page : nextPartIdx + 1);
                    PreloadOnlineTarget(partTarget, page, feed.uuid, PreloadReason.Swipe, nextPart: direction > 0);
                }
                return;
            }
            if (!TryPeekAdjacentTarget(direction, out var target, out _)) return;
            PreloadOnlineTarget(target, 0, target.Key, PreloadReason.Swipe);
        }

        bool FreshPreload => HasPreloadedAdjacentDescriptor && IsDescriptorFreshForCurrentAuth(preloadedDescriptor) &&
            Time.unscaledTime - preloadResolvedAt < 60f;

        bool MatchesPreload(string key, int page, string quality) => !string.IsNullOrEmpty(key) &&
            preloadMediaKey == key && preloadPartPage == page && preloadQualityKey == quality;

        void PreloadOnlineTarget(CatalogMedia target, int page, string content, PreloadReason reason, bool nextPart = false)
        {
            bool external = target.Source == ExternalSourceRules.SourceId;
            bool prepare = false;
#if ABPLAYER_PICO
            var dy = originalDescriptor?.Douyin;
            prepare = external && dy != null && !resolving && !switching && HasCurrentFrame &&
                CatalogHomeView.Instance?.DouyinLayout == true &&
                PlayerApp.GetNetworkManager()?.ExternalClient?.CanPrepareDouyin(target, dy) == true;
#endif
            if (target.MovieId > 0 || (external && !prepare) || RemoteMediaRules.IsRemoteMediaSource(target.Source) ||
                (target.Source == "bilibili" && BilibiliClient.LiveRoomId(target.Uri) > 0) ||
                PlaybackSourceResolverRegistry.Current is not IPlaybackSourceResolver resolver)
            {
                ClearAdjacentPreload();
                return;
            }
            string key = MediaIdentityKey(target);
            string qKey = plugin?.CurrentQualityKey ?? "auto";
            if (string.IsNullOrEmpty(key)) return;
            if (MatchesPreload(key, page, qKey) && (preloadInFlight || FreshPreload))
            {
                preloadReason = reason;
                return;
            }

            ClearAdjacentPreload();
#if ABPLAYER_PICO
            // MyDouyin retains a bounded number of sessions. Repeated aborted swipes must not evict the current stream.
            if (prepare)
            {
                if (dy.PreloadAt < 0) return;
                dy.PreloadAt = -1;
            }
#endif
            preloadMediaKey = key;
            preloadQualityKey = qKey;
            preloadPartPage = page;
            preloadReason = reason;
            preloadInFlight = true;
            preloadStartedAt = Time.unscaledTime;
            preloadCoroutine = StartCoroutine(PreloadOnlineMediaRoutine(resolver, target, page, qKey, content, nextPart, selection));
        }

        IEnumerator PreloadOnlineMediaRoutine(IPlaybackSourceResolver resolver, CatalogMedia target, int reqPage,
            string qKey, string content, bool nextPart, int version)
        {
            string expectedKey = MediaIdentityKey(target);
            PlaybackSourceDescriptor desc = null;
#if ABPLAYER_PICO
            if (target.Source == ExternalSourceRules.SourceId)
                yield return PlayerApp.GetNetworkManager().ExternalClient.ResolveOnlineSource(target, reqPage, qKey, d => desc = d, preparing: true);
            else
#endif
                yield return resolver.ResolveOnlineSource(target, reqPage, qKey, d => desc = d, forceRefresh: false);
            if (!MatchesPreload(expectedKey, reqPage, qKey))
                yield break;
            preloadInFlight = false;
            preloadCoroutine = null;
#if ABPLAYER_PICO
            if (target.Source == ExternalSourceRules.SourceId && desc?.Douyin == null) desc = null;
#endif
            if (desc != null && string.IsNullOrEmpty(desc.Error) && desc.HasVideo && IsDescriptorFreshForCurrentAuth(desc))
            {
                preloadedDescriptor = desc;
                preloadResolvedAt = Time.unscaledTime;
                // A fast release can already be waiting for this result in OpenSelected.
                if (version != selection || !HasCurrentFrame || switching || resolving ||
                    suspended != Suspension.None || plugin.CurrentQualityKey != qKey) yield break;
                var plannedFeed = new Feed { uuid = content, catalogMedia = target, seekable = desc.Seekable };
                long position = (long)Math.Round(OnlineStartSeconds(plannedFeed, desc, nextPart) * 1000d);
                plugin.PrepareAdjacent(desc, content, position);
            }
            else
            {
                ClearAdjacentPreload();
                nextPreloadCheck = Time.unscaledTime + 5f;
            }
        }

        IEnumerator TryConsumePreloadedOnlineSource(CatalogMedia media, int reqPage, string desiredQuality, Action<PlaybackSourceDescriptor> done)
        {
            string key = MediaIdentityKey(media);
            if (!MatchesPreload(key, reqPage, desiredQuality))
            {
                ClearAdjacentPreload();
                done?.Invoke(null);
                yield break;
            }
            int version = selection;
            // Join the same request on a quick flick. Count time already spent resolving
            // toward the watchdog so a stale preview never gets another full wait.
            float deadline = preloadStartedAt + 5f;
            while (version == selection && preloadInFlight && MatchesPreload(key, reqPage, desiredQuality) &&
                Time.unscaledTime < deadline) yield return null;
            if (version != selection || !MatchesPreload(key, reqPage, desiredQuality)) yield break;
            var hit = FreshPreload ? preloadedDescriptor : null;
#if ABPLAYER_PICO
            if (hit?.Douyin != null) PlayerApp.GetNetworkManager().ExternalClient.RememberQualities(hit);
#endif
            ClearAdjacentPreload(consumed: hit != null);
            done?.Invoke(hit);
        }

        void ClearActivePlaylist()
        {
            activePlaylist.Clear();
            activePlaylistIndex = -1;
            sequentialSource = null;
            pendingNext = false;
        }

        public void SetActivePlaylist(IReadOnlyList<CatalogMedia> items, CatalogMedia current = null)
        {
            ClearActivePlaylist();
            if (items != null)
            {
                var seen = new HashSet<string>();
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (item == null || !string.IsNullOrEmpty(item.Group) || item.ExternalAuthorChannel != null) continue;
                    if (!string.IsNullOrEmpty(item.Key) && !seen.Add(item.Key)) continue;
                    activePlaylist.Add(item);
                }
            }
            string currentKey = current?.Key ?? CurrentPlayingFeed?.catalogMedia?.Key;
            activePlaylistIndex = string.IsNullOrEmpty(currentKey)
                ? -1
                : activePlaylist.FindIndex(m => m.Key == currentKey);
            if (activePlaylistIndex < 0 && current != null && string.IsNullOrEmpty(current.Group))
            {
                activePlaylist.Add(current);
                activePlaylistIndex = activePlaylist.Count - 1;
            }
        }

        static bool IsLiveCard(CatalogMedia media) =>
            (media.Source == "bilibili" && BilibiliClient.LiveRoomId(media.Uri) > 0) ||
            (media.Source == ExternalSourceRules.SourceId && PlayerApp.GetNetworkManager()?.ExternalClient?.GetMeta(media)?.IsLive == true);

        // The end preview and the actual handoff must agree. Keep the original
        // indices (including live rooms) for manual swipes in both directions.
        bool TryPeekContinuation(out CatalogMedia target, out int index, bool allowPanoramic = false)
        {
            target = null;
            index = randomStreamActive ? randomHistoryCursor : activePlaylistIndex;
            var source = CurrentPlayingFeed?.catalogMedia?.Source;
            if (!inFeed || (!allowPanoramic && IsPanoramicPlayback) || source == null || index < 0) return false;
            var items = randomStreamActive ? randomHistory : activePlaylist;
            for (++index; index < items.Count; index++)
            {
                var item = items[index];
                if (item?.Source != source) return false; // Mixed task list boundary.
                if (IsLiveCard(item)) continue;
                target = item;
                return true;
            }
            if (!randomStreamActive) return false;
            bool Eligible(CatalogMedia item) => item.Source == source && !IsLiveCard(item) && !randomSeenKeys.Contains(item.Key);
            if (pendingRandomNextMedia == null || !Eligible(pendingRandomNextMedia))
                pendingRandomNextMedia = PickRandomUnseenMedia(null, Eligible);
            target = pendingRandomNextMedia;
            return target != null;
        }

        IEnumerator AdvanceAfterEnd(int version)
        {
            pendingNext = false;
            if (randomStreamActive) RememberDisplayedShort();
            if (TryPeekContinuation(out var next, out int index, allowPanoramic: true))
            {
                SwitchToAdjacent(next, 1, index, automatic: true);
                yield break;
            }

            // Join the grid's page request. A manual switch or leaving the player owns the
            // next selection, even if the old request finishes much later.
            var state = randomStreamActive ? randomSourceState : sequentialSource;
            var home = CatalogHomeView.Instance;
            // Bound automatic paging even if a feed consists entirely of live rooms.
            for (int page = 0; page < 3 && home && state != null && state.Generation == sequentialGeneration &&
                index == (randomStreamActive ? randomHistory.Count : activePlaylist.Count) && EndMode == PlaybackEndMode.Next; page++)
            {
                int before = activePlaylist.Count;
                string cursor = state.Next;
                if (!(CurrentPlayingFeed.catalogMedia?.Source == "bilibili"
                    ? home.RequestMoreBilibili(state)
                    : home.RequestMoreExternal(state))) break;
                topBar?.ShowFeedback("正在加载下一条…", 1.8f);
                while (state.Loading && activePlaylist.Count == before && state.Generation == sequentialGeneration &&
                    version == selection && reachedEnd && EndMode == PlaybackEndMode.Next)
                    yield return null;
                if (!inFeed || version != selection || !reachedEnd) yield break;
                if (EndMode == PlaybackEndMode.Repeat)
                {
                    RepeatCurrentPart();
                    yield break;
                }
                if (EndMode != PlaybackEndMode.Next || state.Generation != sequentialGeneration || activePlaylist.Count <= before) break;
                if (TryPeekContinuation(out next, out index, allowPanoramic: true))
                {
                    SwitchToAdjacent(next, 1, index, automatic: true);
                    yield break;
                }
                if (state.Next == cursor) break;
            }
            PlayerApp.GetViewModel()?.ExitPlayback();
        }

        public bool SwitchAdjacentMedia(int direction)
        {
            if (!inFeed || direction == 0 || IsPanoramicPlayback) return false;
            pendingNext = false;
            if (TryPeekAdjacentPart(direction, out int nextPartIdx, out string partLabel, out string partBoundaryHint))
            {
                if (SwitchPartCore(nextPartIdx, fromPartEnded: false))
                {
                    Haptics.Confirm();
                    string prefix = direction > 0 ? "下一集" : "上一集";
                    topBar?.ShowFeedback(string.IsNullOrWhiteSpace(partLabel) ? prefix : $"{prefix}：{partLabel}", 2.2f);
                    return true;
                }
                return false;
            }
            if (direction > 0 && CanLoadNextPage)
            {
                // Multiple forward swipes join the same request and advance exactly once.
                pendingNext = CatalogHomeView.Instance?.RequestMoreExternal(sequentialSource) == true;
                topBar?.ShowFeedback(pendingNext ? "正在加载下一条…" : "请稍后再滑动重试", 1.8f);
                return pendingNext;
            }
            // The first frame can arrive between Update and a swipe in the same frame.
            if (randomStreamActive) RememberDisplayedShort();
            int step = direction > 0 ? 1 : -1;
            if (!TryPeekAdjacentTarget(step, out var nextMedia, out string boundaryHint) || nextMedia == null)
            {
                string hint = !string.IsNullOrEmpty(partBoundaryHint) ? partBoundaryHint : boundaryHint;
                if (!string.IsNullOrEmpty(hint))
                {
                    Haptics.Tick();
                    topBar?.ShowFeedback(hint, 1.8f);
                }
                return false;
            }
            SwitchToAdjacent(nextMedia, step, (randomStreamActive ? randomHistoryCursor : activePlaylistIndex) + step, automatic: false);
            return true;
        }

        void SwitchToAdjacent(CatalogMedia nextMedia, int step, int index, bool automatic)
        {
            bool keepRealtime3D = !explicitForce2D && !pendingExplicitForce2D && refresh2D == null &&
                ((!switching && stereoFromConvertedTrack && stereo && (plugin == null || plugin.NativeEyeFlatten < 1f)) ||
                 pendingExplicit3D || play3DClick);

            string prefix;
            if (randomStreamActive)
            {
                if (step > 0)
                {
                    if (index < randomHistory.Count)
                    {
                        randomHistoryCursor = index;
                        prefix = "下一部";
                    }
                    else
                    {
                        pendingRandomNextMedia = null;
                        randomHistory.Add(nextMedia);
                        randomHistoryCursor = randomHistory.Count - 1;
                        MarkRandomSeen(nextMedia);
                        MaybeExpandRandomPoolInBackground();
                        prefix = "随机下一部";
                    }
                }
                else
                {
                    if (randomHistoryCursor > 0)
                    {
                        randomHistoryCursor--;
                        prefix = "回看上一部";
                    }
                    else
                    {
                        pendingRandomPrevMedia = null;
                        randomHistory.Insert(0, nextMedia);
                        randomHistoryCursor = 0;
                        MarkRandomSeen(nextMedia);
                        MaybeExpandRandomPoolInBackground();
                        prefix = "随机新片";
                    }
                }
                pendingRandomNextMedia = null;
                pendingRandomPrevMedia = null;
                int idx = activePlaylist.FindIndex(m => m != null && m.Key == nextMedia.Key);
                if (idx >= 0) activePlaylistIndex = idx;
                var nextCache = PlayerApp.GetNetworkManager()?.Catalog?.Find(nextMedia);
                bool forcePc3D = keepRealtime3D && nextCache != null && (nextCache.Full || nextCache.Realtime);
                if (!automatic) Haptics.Confirm();
                PlaySingleMedia(nextMedia, nextCache, force2D: false, part: -1, preserveRandomHistory: true, force3D: forcePc3D, hideControls: true);
            }
            else
            {
                activePlaylistIndex = index;
                prefix = step > 0 ? "下一部" : "上一部";
                var repo = PlayerApp.GetNetworkManager()?.Catalog;
                int nextPart = nextMedia.FileId > 0 ? nextMedia.FileId : -1;
                var nextCache = nextMedia.Source == "local" && nextMedia.MovieId > 0 && nextPart > 0
                    ? repo?.FindForPart(nextMedia, nextPart, partIndex: -1, partCount: 2)
                    : repo?.Find(nextMedia);
                bool forcePc3D = keepRealtime3D && nextCache != null && (nextCache.Full || nextCache.Realtime);
                if (!automatic) Haptics.Confirm();
                PlaySingleMedia(nextMedia, nextCache, force2D: false, part: nextPart, force3D: forcePc3D, hideControls: true);
            }

            string title = string.IsNullOrWhiteSpace(nextMedia.Title) ? "未命名视频" : nextMedia.Title;
            topBar?.ShowFeedback($"{prefix}：{title}", 2.2f);
        }

        const double BilibiliUrlExpiryThresholdSec = 90d * 60d;

        bool IsOriginalBilibiliDescriptorStale() =>
            CurrentPlayingFeed?.catalogMedia != null &&
            !CurrentPlayingFeed.isExternalLaunch &&
            CurrentPlayingFeed.avmMovieId <= 0 &&
            string.Equals(CurrentPlayingFeed.catalogMedia.Source, "bilibili", StringComparison.OrdinalIgnoreCase) &&
            originalDescriptorResolvedAt > 0d &&
            (Time.realtimeSinceStartupAsDouble - originalDescriptorResolvedAt) > BilibiliUrlExpiryThresholdSec &&
            PlaybackSourceResolverRegistry.Current != null;

        public bool ReloadWithPreferredQuality(string previousQualityKey = null, string liveKey = null)
        {
            var media = CurrentPlayingFeed?.catalogMedia;
            if (!inFeed || media == null || CurrentPlayingFeed.avmMovieId > 0 || CurrentPlayingFeed.isExternalLaunch ||
                stereoFromConvertedTrack || switching || converting || !plugin || !plugin.HasFrame)
                return false;
            var resolver = PlaybackSourceResolverRegistry.Current;
            if (resolver == null)
                return false;
            bool live = originalDescriptor?.IsBilibiliLive == true;
            if (live && resolving) return false;
            string desiredKey = live ? liveKey ?? "auto" : plugin.CurrentQualityKey;
            if (live && desiredKey == originalDescriptor.LivePreference &&
                (desiredKey == "auto" || desiredKey == originalDescriptor.ActiveQuality)) return false;
            if (!live && originalDescriptor != null && !string.IsNullOrEmpty(originalDescriptor.ActiveQuality) &&
                !string.Equals(desiredKey, "auto", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(MyVulkanSurfacePlugin.NormalizeQualityKey(originalDescriptor.ActiveQuality), desiredKey, StringComparison.OrdinalIgnoreCase) &&
                !(originalDescriptor.Source == "bilibili" &&
                  (BilibiliClient.BelowRequestedResolution(desiredKey, plugin.ActiveVideoWidth, plugin.ActiveVideoHeight) ||
                   (desiredKey == "4k" && previousQualityKey == "auto" &&
                    originalDescriptor.Qualities.Exists(q => q.Key == "4k" && q.Qn == 122)))) &&
                !(originalDescriptor.Source == ExternalSourceRules.SourceId &&
                  ExternalSourceRules.BelowRequestedQuality(desiredKey, plugin.ActiveVideoWidth, plugin.ActiveVideoHeight)))
            {
                return false;
            }
            string rollbackKey = live ? null : !string.IsNullOrWhiteSpace(previousQualityKey) ? previousQualityKey : lastAppliedQualityKey;
            string expectedSessionId = plugin.currentTrackedPlaySessionId;
            string expectedTrackId = plugin.CurrentTrackId;
            int expectedGen = PlaybackSessionGeneration;
            selection++;
            resolving = true;
            RefreshPlaybackState();
            StartCoroutine(ResolveAndReloadQuality(selection, expectedGen, expectedSessionId, expectedTrackId, media, CurrentPartPage, desiredKey, rollbackKey));
            return true;
        }

        IEnumerator ResolveAndReloadQuality(
            int version,
            int expectedGen,
            string expectedSessionId,
            string expectedTrackId,
            CatalogMedia media,
            int partPage,
            string preferredQuality,
            string previousQualityKey)
        {
            var resolver = PlaybackSourceResolverRegistry.Current;
            if (resolver == null)
            {
                if (version == selection)
                {
                    resolving = false;
                    RefreshPlaybackState();
                }
                yield break;
            }
            PlaybackSourceDescriptor nextDesc = null;
            bool retryLowerStream = media.Source == "bilibili" && originalDescriptor?.IsBilibiliLive == false &&
                BilibiliClient.BelowRequestedResolution(preferredQuality, plugin.ActiveVideoWidth, plugin.ActiveVideoHeight);
            yield return resolver.ResolveOnlineSource(media, partPage, preferredQuality, d => nextDesc = d, forceRefresh: retryLowerStream);
            if (nextDesc != null && !IsDescriptorFreshForCurrentAuth(nextDesc))
            {
                nextDesc = null;
                yield return resolver.ResolveOnlineSource(media, partPage, preferredQuality, d => nextDesc = d, forceRefresh: true);
                if (nextDesc != null && !IsDescriptorFreshForCurrentAuth(nextDesc))
                {
                    if (version == selection)
                    {
                        resolving = false;
                        RefreshPlaybackState();
                    }
                    yield break;
                }
            }
            bool trackOrModeChanged = stereoFromConvertedTrack || switching || converting ||
                expectedGen != PlaybackSessionGeneration ||
                !string.Equals(plugin?.currentTrackedPlaySessionId, expectedSessionId, StringComparison.Ordinal) ||
                !string.Equals(plugin?.CurrentTrackId, expectedTrackId, StringComparison.Ordinal);
            if (version != selection || !inFeed || CurrentPlayingFeed == null || trackOrModeChanged)
            {
                if (version == selection)
                {
                    resolving = false;
                    if (trackOrModeChanged && !string.IsNullOrWhiteSpace(previousQualityKey))
                        plugin?.SetPreferredQualityKey(previousQualityKey, persist: true);
                    RefreshPlaybackState();
                }
                yield break;
            }
            resolving = false;
            if (nextDesc == null || !string.IsNullOrEmpty(nextDesc.Error) || !nextDesc.HasVideo)
            {
                if (!string.IsNullOrWhiteSpace(previousQualityKey))
                    plugin?.SetPreferredQualityKey(previousQualityKey, persist: true);
                topBar?.ShowFeedback(nextDesc?.Error ?? "清晰度切换失败", 2.4f);
                RefreshPlaybackState();
                yield break;
            }
            if (nextDesc.IsBilibiliLive && preferredQuality != "auto" && nextDesc.ActiveQuality != preferredQuality)
            {
                string actual = nextDesc.Qualities.Find(q => q.Key == nextDesc.ActiveQuality)?.Label;
                topBar?.ShowFeedback($"直播间未提供所选画质，当前为{actual}", 3f);
            }
            long livePosMs = plugin && !nextDesc.IsBilibiliLive ? plugin.EffectivePositionMs : 0L;
            double liveResumeSec = livePosMs > 500L ? livePosMs / 1000d : 0d;
            ApplyResolvedDescriptor(CurrentPlayingFeed, nextDesc, preserveExistingParts: true);
            resumeSeconds = requestedResume = liveResumeSec;
            OpenDescriptorDecoder(nextDesc);
        }

        public void PlayExternalLaunch(ExternalLaunchRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.VideoUrl)) return;
            StopCalibrationDemoCoroutine();
            PreferFlatPreviewForCurrentFeed = false;
            pendingExplicitForce2D = false;
            var desc = request.ToDescriptor();
#if ABPLAYER_PICO
            // External players can pass a title or only a URI. Apply the same layout
            // markers as the library, without inspecting the host, credentials or query.
            string formatName = request.Title;
            if (string.IsNullOrWhiteSpace(formatName) &&
                Uri.TryCreate(request.VideoUrl, UriKind.Absolute, out var mediaUri))
            {
                string path = mediaUri.AbsolutePath;
                formatName = Uri.UnescapeDataString(path.Substring(path.LastIndexOf('/') + 1));
            }
            if (!string.IsNullOrEmpty(formatName))
            {
                InferAvmFormat(new Feed { title = formatName }, null, out var viewType, out var layout, out _);
                desc.ViewType = viewType;
                desc.StereoMode = layout;
            }
#endif
            string author = request.FromBrowser ? "网页视频" : "外部视频";
            var feed = new Feed
            {
                uuid = desc.ContentKey,
                title = desc.Title,
                author = author,
                user_name = author,
                video_url = desc.PrimaryVideoUrl,
                seekable = desc.Seekable,
                view_type = string.IsNullOrWhiteSpace(desc.ViewType) ? "flat" : desc.ViewType,
                stereo_mode = string.IsNullOrWhiteSpace(desc.StereoMode) ? "mono" : desc.StereoMode,
                sourceDescriptor = desc,
                externalDeliveryId = request.DeliveryId,
                isExternalLaunch = true,
                startStereo = false
            };
            ResetRandomStreamState();
            ClearAdjacentPreload();
            ClearActivePlaylist();
            PlayerApp.GetViewModel()?.SwitchToFeedStreamView();
            PlayerApp.GetUIController()?.BeginVideo(hideControls: false, fromLibrary: false);
            PlayFeed(feed, 0);
            PlayerApp.GetAppModel()?.SetCurrentFeed(feed);
        }

        public bool PlayDepthCalibrationDemo()
        {
            string url;
            if (Application.platform == RuntimePlatform.Android)
            {
                url = "asset:///Depth/" + OnDeviceDepthController.CalibrationDemoFile;
            }
            else
            {
                string localPath = System.IO.Path.Combine(
                    Application.streamingAssetsPath, "Depth", OnDeviceDepthController.CalibrationDemoFile);
                if (!System.IO.File.Exists(localPath))
                {
                    Debug.LogWarning("[OnDeviceDepth] Missing calibration demo clip: " + localPath);
                    return false;
                }
                url = new Uri(localPath).AbsoluteUri;
            }

            StopCalibrationDemoCoroutine();
            PreferFlatPreviewForCurrentFeed = false;
            pendingExplicitForce2D = false;

            var desc = PlaybackSourceDescriptor.FromSingleUrl(
                contentKey: "abplayer:depth-calibration-demo",
                source: "local",
                url: url,
                seekable: true,
                bypassCache: true);
            desc.Title = "端侧 3D 视觉调校示例";
            desc.ViewType = "flat";
            desc.StereoMode = "mono";
            desc.AllowPcRtx3D = false;
            desc.IsExternalLaunch = true;
            desc.DurationSeconds = 12.25d;

            var feed = new Feed
            {
                uuid = desc.ContentKey,
                title = desc.Title,
                author = "3D 调校示例",
                user_name = "3D 调校示例",
                video_url = url,
                seekable = true,
                duration = 12.25f,
                view_type = "flat",
                stereo_mode = "mono",
                sourceDescriptor = desc,
                isExternalLaunch = true,
                isCalibrationDemo = true,
                startStereo = false
            };

            ResetRandomStreamState();
            ClearAdjacentPreload();
            ClearActivePlaylist();
            var vm = PlayerApp.GetViewModel();
            if (vm != null)
            {
                vm.SettingsOverlayOpen.Value = false;
                vm.SwitchToFeedStreamView();
            }
            PlayerApp.GetUIController()?.BeginVideo(hideControls: false, fromLibrary: false);
            PlayFeed(feed, 0);
            PlayerApp.GetAppModel()?.SetCurrentFeed(feed);
            calibrationAutoEnable = StartCoroutine(AutoActivateCalibrationDemo(PlaybackSessionGeneration));
            return true;
        }

        public void ExitDepthCalibrationDemo()
        {
            StopCalibrationDemoCoroutine();
            topBar?.CloseDepthCalibrationPopup();
            if (IsCalibrationDemoActive)
            {
                PlayerApp.GetViewModel()?.NavigateBack();
            }
        }

        void StopCalibrationDemoCoroutine()
        {
            if (calibrationAutoEnable != null)
            {
                StopCoroutine(calibrationAutoEnable);
                calibrationAutoEnable = null;
            }
        }

        System.Collections.IEnumerator AutoActivateCalibrationDemo(int sessionGen)
        {
            float deadline = Time.realtimeSinceStartup + 12f;
            while (Time.realtimeSinceStartup < deadline)
            {
                if (!inFeed || PlaybackSessionGeneration != sessionGen || CurrentPlayingFeed == null || !CurrentPlayingFeed.isCalibrationDemo)
                {
                    calibrationAutoEnable = null;
                    yield break;
                }
                if (plugin && plugin.HasFrame && !resolving && !plugin.resumeTransitionActive)
                {
                    if (!IsOnDevice3DActive && CanUseOnDevice3DForCurrentFeed)
                        SetOnDevice3DEnabled(true);
                    topBar?.OpenDepthCalibrationPopup();
                    calibrationAutoEnable = null;
                    yield break;
                }
                yield return null;
            }
            calibrationAutoEnable = null;
        }

        public void PlaySingleMedia(
            CatalogMedia media,
            SpatialCacheItem cache,
            bool force2D = false,
            int part = -1,
            IReadOnlyList<CatalogMedia> playlist = null,
            bool randomMode = false,
            CatalogBrowseState randomBrowseState = null,
            bool preserveRandomHistory = false, bool force3D = false,
            CatalogBrowseState browseState = null, bool hideControls = false)
        {
            if(media==null)return;
            // Adjacent navigation has no explicit part argument. Preserve the
            // file selected in a PC folder, including variants of one movie.
            if (part <= 0 && media.IsPcFile)
                part = media.FileId;
            PreferFlatPreviewForCurrentFeed = false;
            if (playlist != null)
            {
                SetActivePlaylist(playlist, media);
                sequentialSource = browseState;
                sequentialGeneration = (randomMode ? randomBrowseState : browseState)?.Generation ?? 0;
            }
            else if(activePlaylist.Count==0) SetActivePlaylist(new[] { media },media);
            else
            {
                int idx=activePlaylist.FindIndex(m=>m!=null && m.Key==media.Key);
                if(idx>=0) activePlaylistIndex=idx;
            }
            if (!preserveRandomHistory)
            {
                if (randomStreamActive || randomMode) ClearAdjacentPreload();
                ResetRandomStreamState();
                if (randomMode)
                {
                    randomStreamActive = true;
                    randomSourceState = randomBrowseState;
                    randomWatchHistory = PlayerApp.GetNetworkManager().Catalog.Bilibili.ShortHistory;
                    randomHistory.Add(media);
                    randomHistoryCursor = 0;
                    MarkRandomSeen(media);
                    MaybeExpandRandomPoolInBackground();
                }
            }
            pendingShortDisplay = randomStreamActive ? media : null;
            var network=PlayerApp.GetNetworkManager();
            if(media.Source=="local" && media.MovieId>0 && part>0 && cache!=null &&
               cache.Media!=null && cache.Media.FileId>0 && cache.Media.FileId!=part)
                cache=network?.Catalog?.FindForPart(media, part, partIndex: -1, partCount: 2);
            else if(string.Equals(media.Source, "bilibili", StringComparison.OrdinalIgnoreCase) && part > 0)
            {
                string partUri = CatalogMedia.CanonicalBilibiliUri(media.Uri, part);
                if(!string.Equals(partUri, media.Uri, StringComparison.Ordinal))
                    cache = network?.Catalog?.Find(new CatalogMedia { Source = media.Source, Uri = partUri });
            }
            bool explicit2D = force2D;
            pendingExplicitForce2D=explicit2D;
            pendingExplicit3D=force3D;
            var feed=new Feed {uuid=media.Key,title=media.Title,author=media.Author,user_name=media.Author,
                video_url="",thumbnail_url=media.Cover,avmMovieId=media.MovieId,
                duration=media.Duration,seekable=true,
                view_type=media.Projection??"flat",
                stereo_mode=media.Native ? (media.Layout=="tb" ? "tb" : "sbs") : "mono",
                catalogMedia=media, spatialCache=cache,
                requestedPart=part};
            // Save & close any active AVM ticket before clearing it and notifying CurrentFeed subscribers.
            SaveProgress(ended: true, finished: false, flushDisk: false);
            ticket = null;
            bool fromLibrary = !inFeed;
            PlayerApp.GetAppModel()?.SetCurrentFeed(feed);
            PlayerApp.GetViewModel()?.SwitchToFeedStreamView();
            PlayerApp.GetUIController()?.BeginVideo(hideControls, fromLibrary);
            PlayFeed(feed,activePlaylistIndex >= 0 ? activePlaylistIndex : 0);
            if (HasSequentialSource && activePlaylistIndex >= activePlaylist.Count - 4)
                CatalogHomeView.Instance?.RequestMoreExternal(sequentialSource);
        }
        bool stereoFromConvertedTrack;
        bool autoFallback2DUsed;
        void ResetConversion(Feed feed)
        {
            if (observedCache != null) observedCache.CacheRefreshed -= InvalidateMissingCache;
            observedCache = null;
            topBar?.FormatPopup?.DismissRestart();
            Cancel2DRefresh();
            plugin?.ForceAbortOnDevice3D();
            if(monitor!=null)StopCoroutine(monitor);
            monitor=null;StopCompatMonitor();originalUrl="";originalDescriptor=null;originalDescriptorResolvedAt=-1d;conversionMessage="";switching=converting=false;stereo=feed?.startStereo==true;
            autoFallback2DUsed=false;
            ClearJumpStartHint();
            stereoFromConvertedTrack=stereo && feed?.catalogMedia?.Native!=true;
            var sync = Relighted.GetSyncShaderVariable();
            if (sync) sync._Immersive = feed != null && Relighted.GetImmersiveHaloMode() ? 1f : 0f;
        }
        public static bool Covered(double duration,double now,double buffered,double rate)
        {
            if(duration<=0 || now<0 || buffered<now || rate<=0 || !double.IsFinite(rate))return false;
            double lead = rate >= 1.25 ? 8.0 : 16.0;
            double required = rate >= 1.25
                ? Math.Min(duration, now + lead)
                : Math.Min(duration, Math.Max(now + lead, duration - rate / 1.20 * Math.Max(0, duration - now - 10.0)));
            return buffered >= required;
        }
        float ComputePartialSeekCap(SpatialCacheItem item)
        {
            if (item == null) return 0f;
            if (item.Full) return 1f;
            double dur = item.Duration > 0 ? item.Duration : (CurrentPlayingFeed?.duration ?? 0d);
            if (dur <= 0) return 0f;
            double safeEnd = Math.Max(0d, item.Buffered - 1.5d);
            return Mathf.Clamp01((float)(safeEnd / dur));
        }
        void ApplyPartialOrFullSeekLimit(SpatialCacheItem item)
        {
            bool fullSeek = !stereo || item == null || item.Full || RealtimeTrack;
            if (fullSeek)
            {
                if (CurrentPlayingFeed != null) CurrentPlayingFeed.seekable = true;
                plugin.SetSeekAvailable(true);
                return;
            }
            if (CurrentPlayingFeed?.catalogMedia != null)
            {
                CurrentPlayingFeed.seekable = true;
                plugin.SetSeekLimit(true, ComputePartialSeekCap(item));
            }
            else
            {
                if (CurrentPlayingFeed != null) CurrentPlayingFeed.seekable = false;
                plugin.SetSeekAvailable(false);
            }
        }
        internal void ReturnToOriginal2DFromEnhance(double resumeAtSec, string feedbackMessage = null) =>
            SwitchDirectlyTo2D(resumeAtSec, feedbackMessage);

        void SwitchDirectlyTo2D(double resumeAtSec, string feedbackMessage = null, SpatialCacheItem continueWatching = null, bool skipStaleCheck = false)
        {
            if (CurrentPlayingFeed == null || !HasOriginal2DSource) return;
            if (!skipStaleCheck && IsOriginalBilibiliDescriptorStale())
            {
                StartFresh2DSwitch(resumeAtSec, feedbackMessage, continueWatching);
                return;
            }
            if (monitor != null) { StopCoroutine(monitor); monitor = null; }
            plugin.CancelSecondaryTrack();
            switching = converting = false;
            ClearJumpStartHint();
            stereo = false;
            stereoFromConvertedTrack = false;
            conversionMessage = "";
            CurrentPlayingFeed.stereo_mode = "mono";
            CurrentPlayingFeed.seekable = originalDescriptor == null || originalDescriptor.Seekable;
            CurrentPlayingFeed.startStereo = false;
            plugin.SetStereoLayout(0);
            plugin.SetSeekAvailable(CurrentPlayingFeed.seekable);
            resumeSeconds = requestedResume = Math.Max(0d, resumeAtSec);
            if (originalDescriptor != null && originalDescriptor.HasVideo)
            {
                OpenOriginalDescriptorWithCompat();
            }
            else
            {
                OpenDecoder(originalUrl);
            }
            if (!string.IsNullOrEmpty(feedbackMessage)) topBar?.ShowFeedback(feedbackMessage, 3.2f);
            if (continueWatching != null && !continueWatching.Full && continueWatching.State != "error")
            {
                MonitorJob(continueWatching, waitForFrame: true);
            }
            topBar?.RefreshToolbar();
        }
        Coroutine refresh2D;
        void Cancel2DRefresh()
        {
            if (refresh2D == null) return;
            StopCoroutine(refresh2D);
            refresh2D = null;
            resolving = switching = false;
        }

        void StartFresh2DSwitch(double resumeAtSec, string feedbackMessage, SpatialCacheItem continueWatching)
        {
            if (CurrentPlayingFeed?.catalogMedia == null) return;
            Cancel2DRefresh();
            if (monitor != null) { StopCoroutine(monitor); monitor = null; }
            plugin.CancelSecondaryTrack();
            switching = true;
            converting = false;
            ClearJumpStartHint();
            PlayerApp.GetNetworkManager()?.Catalog?.Bilibili?.InvalidateDashCache(originalDescriptor?.Bvid ?? "", CurrentPartCid);
            int stamp = selection;
            resolving = true;
            RefreshPlaybackState();
            refresh2D = StartCoroutine(RefreshStale2DAndSwitch(stamp, CurrentPlayingFeed, CurrentPartPage, resumeAtSec, feedbackMessage, continueWatching));
        }
        IEnumerator RefreshStale2DAndSwitch(int stamp, Feed feed, int partPage, double resumeAtSec, string feedbackMessage, SpatialCacheItem continueWatching)
        {
            var resolver = PlaybackSourceResolverRegistry.Current;
            PlaybackSourceDescriptor freshDesc = null;
            if (resolver != null && feed?.catalogMedia != null)
            {
                yield return resolver.ResolveOnlineSource(feed.catalogMedia, partPage, plugin?.CurrentQualityKey ?? "auto", d => freshDesc = d, forceRefresh: true);
            }
            if (stamp != selection || !inFeed || !ReferenceEquals(CurrentPlayingFeed, feed)) yield break;
            resolving = false;
            refresh2D = null;
            if (freshDesc != null && string.IsNullOrEmpty(freshDesc.Error) && freshDesc.HasVideo)
                ApplyResolvedDescriptor(feed, freshDesc, preserveExistingParts: true);
            SwitchDirectlyTo2D(resumeAtSec, feedbackMessage, continueWatching, skipStaleCheck: true);
        }
        void SwitchDirectlyTo3DFromStart(SpatialCacheItem item)
        {
            if (CurrentPlayingFeed == null || item == null || string.IsNullOrEmpty(item.Hls)) return;
            if (monitor != null) { StopCoroutine(monitor); monitor = null; }
            plugin.CancelSecondaryTrack();
            switching = converting = false;
            ClearJumpStartHint();
            CurrentPlayingFeed.spatialCache = item;
            if (IsOnDevice3DActive) plugin.ForceAbortOnDevice3D();
            depthPending = false;
            if (item.Duration > 0) CurrentPlayingFeed.duration = (float)item.Duration;
            int layout = Layout(item.Layout);
            stereo = layout != 0;
            stereoFromConvertedTrack = stereo && !IsCurrentMediaNative;
            CurrentPlayingFeed.stereo_mode = layout == 2 ? "tb" : layout == 1 ? "sbs" : "mono";
            CurrentPlayingFeed.startStereo = stereo;
            plugin.SetStereoLayout(layout);
            resumeSeconds = requestedResume = 0d;
            var spatial = PlayerApp.GetNetworkManager()?.Catalog?.Spatial;
            if (spatial != null && !item.Full) StartCoroutine(spatial.Focus(item));
            OpenDecoder(item.PlaybackHls);
            realtimeTrack = item.Realtime ? plugin.CurrentTrackId : null;
            ApplyPartialOrFullSeekLimit(item);
            if (stereo && !item.Full) monitor = StartCoroutine(WatchFull(item, selection));
        }
        public void ConversionClick()
        {
            if (!CanChangeDepth) return;
            if (IsOnDevice3DActive) { SetOnDevice3DEnabled(false); return; }
            if (stereoFromConvertedTrack && !HasOriginal2DSource)
            {
                var decision = ButtonDecision(Input(true));
                ClearLocalConversion();
                SetConvertedEye(decision.Mode == DepthMode.PcSingleEye);
                return;
            }
            if (stereo)
            {
                var decision = ButtonDecision(Input(true));
                ClearLocalConversion();
                long currentPosMs = decision.TargetMs;
                if (plugin.PlaybackError != null) { SwitchDirectlyTo2D(currentPosMs / 1000d); return; }
                if(IsOriginalBilibiliDescriptorStale())
                {
                    StartFresh2DSwitch(currentPosMs/1000d, null, null);
                    return;
                }
                bool prepared;
                if(originalDescriptor!=null && originalDescriptor.HasVideo)
                {
                    prepared=plugin.PrepareSecondaryDescriptor(originalDescriptor,plugin.currentTrackedContentId,plugin.currentTrackedPlaySessionId,currentPosMs,0);
                }
                else
                {
                    var network=PlayerApp.GetNetworkManager();
                    string token=network.Connections.TokenForRequest(network.avmOrigin,originalUrl);
                    var headers=token.Length==0 ? null : new Dictionary<string,string>{{"X-Access-Token",token}};
                    prepared=plugin.PrepareSecondaryTrack(originalUrl,plugin.currentTrackedContentId,plugin.currentTrackedPlaySessionId,currentPosMs,0,headers);
                }
                if(!prepared)
                {
                    SwitchDirectlyTo2D(currentPosMs/1000d);
                    return;
                }
                switching = true;
                monitor = StartCoroutine(CommitWhenReady(null, conversionEpoch, plugin.SecondaryTrackId));
                return;
            }
            if (SetOnDevice3DEnabled(true)) return;
            if (depthFailed && CanUsePcRtx3DForCurrentFeed)
#if ABPLAYER_PICO
                topBar?.ShowFeedback("端侧 3D 不可用，可在「格式 → 立体与 3D」开启电脑实时 3D", 2.8f);
#else
                topBar?.ShowFeedback("端侧 3D 不可用，可点击「升级 PC 3D」使用电脑 3D", 2.8f);
#endif
        }

        bool MatchesSource(SpatialCacheItem item) => OrdinaryFlat && HasCurrentFrame && MatchesIdentity(item);

        bool MatchesIdentity(SpatialCacheItem item)
        {
            var media = CurrentPlayingFeed?.catalogMedia;
            if (item?.Media == null || media == null ||
                observedCache?.FindJob(item.Id) == null || Panoramic(item.Media.Projection)) return false;
            if (CurrentPlayingFeed.avmMovieId > 0)
                return CurrentFileId > 0 && item.Media.MovieId == CurrentPlayingFeed.avmMovieId && InLibrary(item, ticket) &&
                    (item.Media.FileId == CurrentFileId || (item.Media.FileId == 0 && ticket.Parts.Count == 1));
            return item.Media.CanonicalKey == ResolvePartScopedMedia(media)?.CanonicalKey;
        }

        static bool HasCoverage(SpatialCacheItem item, long positionMs) =>
            item != null && !string.IsNullOrEmpty(item.Hls) && Layout(item.Layout) != 0 &&
            (item.Full || (item.Realtime && positionMs >= 0 && positionMs < item.Duration * 1000d) ||
                (item.State == "ready_partial" && item.DownloadDone &&
                Covered(item.Duration, positionMs / 1000d, item.Buffered, item.RealtimeFactor)));

        bool CanRestart(SpatialCacheItem item) => item?.State == "ready_partial" && item.DownloadDone && item.Buffered >= 8 &&
            !string.IsNullOrEmpty(item.Hls) && !HasCoverage(item, plugin.EffectivePositionMs);

        void AskRestart(SpatialCacheItem item)
        {
            if (!MatchesSource(item) || !CanRestart(item)) return;
            int epoch = conversionEpoch;
            topBar?.FormatPopup?.ConfirmRestart(() =>
            {
                if (epoch != conversionEpoch || !MatchesSource(item)) return;
                var current = LiveCache();
                if (current?.Id != item.Id) return;
                if (HasCoverage(current, plugin.EffectivePositionMs)) BeginPcSwitch(current);
                else if (CanRestart(current)) SwitchDirectlyTo3DFromStart(current);
            });
        }

        void EnqueuePcRtxConversion(CatalogMedia media)
        {
            var repo = observedCache;
            if (repo == null || repo.Busy(media) || !CanUsePcRtx3DForCurrentFeed) return;
            int epoch = ++conversionEpoch;
            converting = true;
            conversionMessage = "";
            var scoped = ResolvePartScopedMedia(media);
            int fileId = CurrentFileId;
            void Submitted(string message)
            {
                if (epoch != conversionEpoch || !inFeed) return;
                var item = fileId > 0 ? repo.FindForPartWithPreset(media, fileId, CurrentPartIndex, PartCount, "quality")
                    : repo.FindWithPreset(scoped, "quality");
                if (!MatchesSource(item) || item.State == "error")
                {
                    converting = false;
                    conversionMessage = message;
                    return;
                }
                MonitorJob(item);
            }
            if (CurrentPlayingFeed.avmMovieId > 0)
            {
                if (fileId <= 0) { converting = false; return; }
                repo.EnqueueForPart(media, fileId, CurrentPartIndex, PartCount, Submitted, focus: true);
            }
            else repo.Enqueue(scoped, Submitted, focus: true);
        }

        void MonitorJob(SpatialCacheItem item, bool waitForFrame = false)
        {
            if (item == null || (!waitForFrame ? !MatchesSource(item) : (!OrdinaryFlat || !MatchesIdentity(item)))) return;
            if (monitor != null) StopCoroutine(monitor);
            converting = true;
            CurrentPlayingFeed.spatialCache = item;
            monitor = StartCoroutine(WaitForStereo(item, ++conversionEpoch, waitForFrame));
        }

        IEnumerator WaitForStereo(SpatialCacheItem item, int epoch, bool waitForFrame = false)
        {
            if (waitForFrame)
            {
                double frameDeadline = Time.realtimeSinceStartupAsDouble + 15d;
                while (epoch == conversionEpoch && inFeed && !stereo && !HasCurrentFrame &&
                       Time.realtimeSinceStartupAsDouble < frameDeadline)
                    yield return null;
                if (epoch != conversionEpoch) yield break;
                if (!inFeed || stereo || !MatchesSource(item))
                {
                    converting = false;
                    ClearJumpStartHint();
                    monitor = null;
                    yield break;
                }
            }
            var net = PlayerApp.GetNetworkManager();
            while (epoch == conversionEpoch && inFeed && !stereo)
            {
                JObject row = null;
                yield return observedCache.Spatial.Get(SpatialClient.ItemPath(item) + "/status",
                    (json, _) => row = json?["item"] as JObject ?? json);
                if (epoch != conversionEpoch) yield break;
                var next = row == null ? null : SpatialCacheItem.Read(row, net.spatialOrigin);
                if (next == null || next.Id != item.Id || next.State == "error" || !MatchesSource(next))
                {
                    conversionMessage = row == null ? "连接失败，可重试" : "3D 准备失败，可重试";
                    break;
                }
                CurrentPlayingFeed.spatialCache = item = next;
                long position = plugin.EffectivePositionMs;
                if (HasCoverage(item, position))
                {
                    ClearJumpStartHint();
                    if (PreparePc(item, PreparePositionMs(item, position)))
                    {
                        while (epoch == conversionEpoch && plugin.SecondaryTrackId != null && !plugin.SecondaryReady)
                            yield return null;
                        if (epoch != conversionEpoch) yield break;
                        if (plugin.SecondaryReady)
                        {
                            monitor = null;
                            converting = false;
                            plugin.NotifyFormatChanged();
                            yield break;
                        }
                    }
                    conversionMessage = plugin.SecondaryError ?? "副轨准备失败，可重试";
                    break;
                }
                canJumpToStereoFromStart = CanRestart(item);
                yield return new WaitForSecondsRealtime(.6f);
            }
            if (epoch == conversionEpoch) { converting = false; ClearJumpStartHint(); monitor = null; }
        }

        string preparedJob, preparedSession, preparedTrack, preparedUrl, realtimeTrack;
        bool RealtimeTrack => stereoFromConvertedTrack && !string.IsNullOrEmpty(realtimeTrack) &&
            plugin && realtimeTrack == plugin.CurrentTrackId;
        internal (string Url, string Bvid, long Cid) ScrubSource
        {
            get
            {
                if (!HasCurrentFrame || switching || resolving) return default;
                // Original video previews depend on the current part, independently of depth eligibility.
                if (stereoFromConvertedTrack && OrdinaryFlat && CurrentPlayingFeed?.spatialCache?.ScrubUrl is { Length: > 0 } pc)
                    return (pc, null, 0);
                if (CurrentPlayingFeed?.avmMovieId > 0 && ticket?.CurrentPart?.ScrubUrl is { Length: > 0 } avm)
                    return (avm, null, 0);
                if (originalDescriptor?.Source == "bilibili" && !string.IsNullOrEmpty(originalDescriptor.Bvid) &&
                    originalDescriptor.Cid > 0 && originalDescriptor.Cid == CurrentPartCid)
                    return (null, originalDescriptor.Bvid, CurrentPartCid);
                return default;
            }
        }
        long PreparePositionMs(SpatialCacheItem item, long positionMs, long leadMs = 5000)
        {
            if (item == null || item.Full || !item.Realtime || !playIntent || leadMs <= 0) return positionMs;
            // Inside the already-persisted prefix, segments are served immediately from disk.
            if (positionMs / 1000d < Math.Max(0d, item.Buffered - 2d)) return positionMs;
            float speed = plugin && plugin.PlaybackSpeed > 0.01f ? Mathf.Clamp(plugin.PlaybackSpeed, 0.25f, 3f) : 1f;
            long target = positionMs + (long)Math.Round(leadMs * speed);
            if (item.Duration > 0d)
            {
                long cap = Math.Max(positionMs, (long)(item.Duration * 1000d) - 500L);
                if (target > cap) target = cap;
            }
            return target;
        }

        int preparedGeneration;
        bool PreparePc(SpatialCacheItem item, long ms)
        {
            if (!MatchesSource(item) || !HasCoverage(item, ms)) return false;
            preparedJob = item.Id;
            preparedGeneration = DecoderGeneration;
            preparedSession = decoderSession;
            preparedUrl = item.PlaybackHls;
            if (!plugin.PrepareSecondaryTrack(preparedUrl, plugin.currentTrackedContentId, decoderSession, ms,
                    Layout(item.Layout), MediaHeaders(preparedUrl)))
                return false;
            preparedTrack = plugin.SecondaryTrackId;
            return true;
        }

        bool PreparedFor(SpatialCacheItem item) => plugin.SecondaryReady && preparedTrack == plugin.SecondaryTrackId &&
            preparedJob == item.Id && preparedUrl == item.PlaybackHls &&
            preparedGeneration == DecoderGeneration && preparedSession == decoderSession;

        bool BeginPcSwitch(SpatialCacheItem item)
        {
            if (!MatchesSource(item) || switching || !HasCoverage(item, plugin.EffectivePositionMs)) return false;
            if (monitor != null) StopCoroutine(monitor);
            converting = false;
            conversionMessage = "";
            ClearJumpStartHint();
            CurrentPlayingFeed.spatialCache = item;
            if (!PreparedFor(item) && !PreparePc(item, PreparePositionMs(item, plugin.EffectivePositionMs)))
            {
                conversionMessage = item.Full ? "无法准备缓存 3D，继续当前播放" : "无法准备电脑实时 3D，继续当前播放";
                return false;
            }
            switching = true;
            monitor = StartCoroutine(CommitWhenReady(item, ++conversionEpoch, plugin.SecondaryTrackId));
            return true;
        }

        IEnumerator CommitWhenReady(SpatialCacheItem item, int epoch, string track)
        {
            // null denotes the original stream. Re-read the live position just before commit.
            bool returning = item == null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                double prepStartedAt = Time.realtimeSinceStartupAsDouble;
                while (epoch == conversionEpoch && track != null && plugin.SecondaryTrackId == track && !plugin.SecondaryReady)
                    yield return null;
                if (epoch != conversionEpoch) yield break;
                if (!HasCurrentFrame || track == null || track != plugin.SecondaryTrackId || !plugin.SecondaryReady) break;
                long position = plugin.EffectivePositionMs;
                if (!returning)
                {
                    if (!PreparedFor(item) || !MatchesSource(item) || !HasCoverage(item, position)) break;
                    long secondary = plugin.SecondaryPositionMs;
                    // When a realtime seek window was prepared slightly ahead of active playback,
                    // let the 2D primary catch up instead of tearing down and cold-starting FFmpeg.
                    if (secondary >= 0 && secondary - position > 1200 && secondary - position <= 12000 && playIntent)
                    {
                        double waitDeadline = Time.realtimeSinceStartupAsDouble + 13d;
                        while (epoch == conversionEpoch && playIntent && track == plugin.SecondaryTrackId && plugin.SecondaryReady &&
                               Time.realtimeSinceStartupAsDouble < waitDeadline)
                        {
                            position = plugin.EffectivePositionMs;
                            secondary = plugin.SecondaryPositionMs;
                            if (secondary < 0 || secondary - position <= 1200 || secondary - position > 12500) break;
                            yield return null;
                        }
                        if (epoch != conversionEpoch) yield break;
                        if (!HasCurrentFrame || track != plugin.SecondaryTrackId || !plugin.SecondaryReady) break;
                        position = plugin.EffectivePositionMs;
                        secondary = plugin.SecondaryPositionMs;
                        if (!PreparedFor(item) || !MatchesSource(item) || !HasCoverage(item, position)) break;
                    }
                    if (secondary < 0 || Math.Abs(secondary - position) > 1200)
                    {
                        long elapsedMs = (long)Math.Clamp((Time.realtimeSinceStartupAsDouble - prepStartedAt) * 1000d, 3000d, 9000d);
                        if (attempt == 2 || !PreparePc(item, PreparePositionMs(item, position, elapsedMs))) break;
                        track = plugin.SecondaryTrackId;
                        continue;
                    }
                }
                bool handingOffToStereoTrack = !returning && IsOnDevice3DActive && plugin.SecondaryReady;
                if (IsOnDevice3DActive) { depthPending = false; plugin.ForceAbortOnDevice3D(preserveStereoUpgradeFeather: handingOffToStereoTrack); }
                var look = CatalogAppearance.Active;
                if (plugin.CommitTrackSwitch(returning ? look.depthOutSeconds : look.depthInSeconds))
                {
                    monitor = null;
                    yield break;
                }
                plugin.ClearStereoUpgradeFeatherHandoff();
                break;
            }
            if (epoch != conversionEpoch) yield break;
            switching = false;
            monitor = null;
            plugin.CancelSecondaryTrack();
            if (returning) SwitchDirectlyTo2D(RecoveryMs / 1000d);
            else PcFailed(PlaybackEvent.TrackFailed);
        }

        void OnTrackCommitted(string content, string session, string track)
        {
            if (!IsFlatPlayback || CurrentPlayingFeed?.catalogMedia == null ||
                session != decoderSession || track != plugin.CurrentTrackId || content != CurrentPlayingFeed.uuid) return;
            if (!switching)
            {
                // A real track switch commit won a race against ClearLocalConversion()/CancelSecondaryTrack():
                // synchronize decoderTrack / stereo / feed state with the authoritative committed track, and if
                // cache invalidation cleared spatialCache while landing on a converted stereo track, cleanly return to 2D.
                stereo = plugin.StereoLayout != 0;
                stereoFromConvertedTrack = stereo && !IsCurrentMediaNative;
                converting = false;
                conversionMessage = "";
                ClearJumpStartHint();
                DecoderOpened(content, session);
                CurrentPlayingFeed.startStereo = stereo;
                CurrentPlayingFeed.stereo_mode = stereo ? (plugin.StereoLayout == 2 ? "tb" : "sbs") : "mono";
                if (stereoFromConvertedTrack && CurrentPlayingFeed.spatialCache == null && HasOriginal2DSource && !resolving)
                    PcFailed();
                else
                    RefreshPlaybackState();
                topBar?.RefreshToolbar();
                return;
            }
            stereo = plugin.StereoLayout != 0;
            stereoFromConvertedTrack = stereo && !IsCurrentMediaNative;
            switching = converting = false;
            conversionMessage = "";
            ClearJumpStartHint();
            DecoderOpened(content, session);
            CurrentPlayingFeed.startStereo = stereo;
            CurrentPlayingFeed.stereo_mode = stereo ? (plugin.StereoLayout == 2 ? "tb" : "sbs") : "mono";
            var item = CurrentPlayingFeed.spatialCache;
            realtimeTrack = stereo && track == preparedTrack && item?.Realtime == true &&
                preparedUrl == item.RealtimeHls ? track : null;
            if (item?.Duration > 0) CurrentPlayingFeed.duration = item.Duration;
            if (!stereo && EnsureCompatMonitorAfter2DCommit())
            {
                // Keep progressive compat seek cap & timeline monitor active after returning to 2D original.
            }
            else
            {
                ApplyPartialOrFullSeekLimit(item);
                if (stereo && item != null && !item.Full) monitor = StartCoroutine(WatchFull(item, selection));
            }
            RefreshPlaybackState();
            topBar?.RefreshToolbar();
        }

        IEnumerator WatchFull(SpatialCacheItem item,int stamp)
        {
            var net=PlayerApp.GetNetworkManager();
            var repo=net.Catalog;
            var client=repo.Spatial;
            var current=item;
            long lastPosMs=plugin.PositionMs;
            double stallSince=-1d;
            while(stamp==selection && inFeed && stereo){
                if(current!=null && !string.IsNullOrEmpty(current.Id))
                {
                    JObject row=null;
                    yield return client.Get(SpatialClient.ItemPath(current)+"/status",(json,_)=>row=json?["item"] as JObject ?? json);
                    if(stamp!=selection || !inFeed || !stereo)yield break;
                    if(row!=null) current=SpatialCacheItem.Read(row,net.spatialOrigin) ?? current;
                }
                var fromRepo=CurrentPlayingFeed.avmMovieId>0 && ticket!=null && ticket.Parts.Count>0
                    ? repo.FindForPart(CurrentPlayingFeed.catalogMedia, ticket.CurrentFileId, ticket.Index, ticket.Parts.Count)
                    : repo.Find(ResolvePartScopedMedia(CurrentPlayingFeed.catalogMedia));
                if(fromRepo!=null && fromRepo.Id == item.Id &&
                    (current==null || fromRepo.Full || fromRepo.Buffered>current.Buffered || fromRepo.State=="error"))
                    current=fromRepo;

                if(current?.Full==true)
                {
                    CurrentPlayingFeed.spatialCache=current;
                    CurrentPlayingFeed.seekable=true;
                    realtimeTrack=null;
                    plugin.SetSeekAvailable(true);
                    conversionMessage="";
                    plugin?.NotifyFormatChanged();
                    break;
                }
                if(current?.State=="error" && stereoFromConvertedTrack && HasOriginal2DSource)
                {
                    PcFailed();
                    yield break;
                }
                if(current!=null)
                {
                    CurrentPlayingFeed.spatialCache=current;
                    if(current.Duration>0) CurrentPlayingFeed.duration=(float)current.Duration;
                    ApplyPartialOrFullSeekLimit(current);
                    int pct=Mathf.Clamp(Mathf.FloorToInt(current.Progress*100f),1,99);
                    conversionMessage = RealtimeTrack
                        ? (plugin.IsLoading ? "电脑实时 3D 正在缓冲…" : $"电脑实时 3D · 可拖动全片 · 已转换 {pct}%")
                        : $"电脑实时 3D 转换中 {pct}% · 可回拖已转进度，切 2D 可快进";

                    // Automatic 3D -> 2D fallback if partial 3D playback stalls at the converted frontier
                    double nowSec=plugin.PositionMs/1000d;
                    bool nearEdge=RealtimeTrack || (current.Buffered>0 && nowSec>=current.Buffered-2.0d);
                    bool stalled=playIntent && plugin.HasFrame && !plugin.resumeTransitionActive &&
                        (plugin.IsLoading || Math.Abs(plugin.PositionMs-lastPosMs)<40);
                    if(nearEdge && stalled)
                    {
                        if(stallSince<0) stallSince=Time.realtimeSinceStartupAsDouble;
                        else if(Time.realtimeSinceStartupAsDouble-stallSince >= (RealtimeTrack ? 14d : 8.0d) &&
                            stereoFromConvertedTrack && HasOriginal2DSource)
                        {
                            SwitchDirectlyTo2D(nowSec,"电脑实时 3D 缓冲不足，已自动回退 2D 原片，后台继续转换",continueWatching:current);
                            yield break;
                        }
                    }
                    else
                    {
                        stallSince=-1d;
                    }
                    lastPosMs=plugin.PositionMs;
                }
                else
                {
                    conversionMessage="电脑实时 3D 转换中 · 可回拖已转进度，切 2D 可快进";
                }
                yield return new WaitForSecondsRealtime(1);
            }
            if(stamp==selection) monitor=null;
        }
    }
}
