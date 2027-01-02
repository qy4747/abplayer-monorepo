using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;
using ABPlayer.Models;

namespace ABPlayer
{
    internal enum PlaybackEndMode { Repeat = 0, Next = 1, Return = 2 }

    public partial class VideoPlayerManager : MonoBehaviour
    {
        public ReactiveProperty<bool> isCurrentVideoReadyAndPlaying { get; } = new ReactiveProperty<bool>(false);
        public Feed CurrentPlayingFeed { get; private set; }
        public int CurrentPlayingIndex { get; private set; } = -1;
        public bool PreferFlatPreviewForCurrentFeed { get; set; }
        public int PlaybackSessionGeneration { get; private set; }
        public PlaybackSourceDescriptor ActiveSourceDescriptor => originalDescriptor;
        public IReadOnlyList<PlaybackQualityOption> AvailableQualities => originalDescriptor?.Qualities;
        bool HasAvmParts => ticket?.Parts != null && ticket.Parts.Count > 0;
        public int CurrentPartIndex => HasAvmParts
            ? (ticket.Index >= 0 && ticket.Index < ticket.Parts.Count ? ticket.Index : -1)
            : (onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count ? onlinePartIndex : -1);
        public int SelectedPartIndex => (pendingPartIndex >= 0 && pendingPartIndex < PartCount)
            ? pendingPartIndex : CurrentPartIndex;
        public int CurrentFileId => ticket?.CurrentFileId ?? 0;
        public long CurrentPartCid => (onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count)
            ? onlineParts[onlinePartIndex].Cid
            : (originalDescriptor?.Cid ?? CurrentPlayingFeed?.bilibiliCid ?? 0L);
        public int CurrentPartPage => (onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count)
            ? Math.Max(1, onlineParts[onlinePartIndex].Page)
            : (originalDescriptor != null && originalDescriptor.PartPage > 0
                ? originalDescriptor.PartPage
                : (CurrentPlayingFeed != null && CurrentPlayingFeed.requestedPart > 0 ? CurrentPlayingFeed.requestedPart : 1));
        public int PartCount => HasAvmParts ? ticket.Parts.Count : onlineParts.Count;
        public string CurrentPartLabel => HasAvmParts
            ? (CurrentPartIndex >= 0 ? FormatPartLabel(CurrentPartIndex) : "")
            : (onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count
                ? FormatOnlinePartLabel(onlineParts[onlinePartIndex], onlinePartIndex)
                : "");
        public string SelectedPartLabel
        {
            get
            {
                int idx = SelectedPartIndex;
                if (idx < 0) return "";
                return HasAvmParts
                    ? FormatPartLabel(idx)
                    : (idx < onlineParts.Count ? FormatOnlinePartLabel(onlineParts[idx], idx) : "");
            }
        }
        readonly List<string> partLabels = new();
        readonly List<PlaybackPartInfo> onlineParts = new();
        int onlinePartIndex = -1;
        int pendingPartIndex = -1;
        // The main picker asks for visible summaries only. Build the full label list
        // only when a control explicitly requests it, never on every selection change.
        public IReadOnlyList<string> PartLabels
        {
            get
            {
                if (partLabels.Count == 0)
                {
                    bool avm = HasAvmParts;
                    int count = PartCount;
                    for (int i = 0; i < count; i++)
                        partLabels.Add(avm ? FormatPartLabel(i) : FormatOnlinePartLabel(onlineParts[i], i));
                }
                return partLabels;
            }
        }
        public IReadOnlyList<PlaybackPartInfo> OnlineParts => onlineParts;
        public event Action PartsChanged;

        MyVulkanSurfacePlugin plugin;
        int selection;
        bool inFeed;
        bool resolving;
        bool reachedEnd;
        const string EndModeKey = "ABPlayer.OnlinePlayback.EndMode";
        const string PreferPartSwitchKey = "ABPlayer.Playback.PreferPartSwitch";
        PlaybackEndMode? endMode;
        static bool? preferPartSwitch;
        static readonly Dictionary<string, bool> scopedPreferPartSwitch = new(StringComparer.Ordinal);
        public static event Action PreferPartSwitchChanged;
        public static bool PreferPartSwitch
        {
            get => preferPartSwitch ??= PlayerApp.GetNetworkManager()?.Connections.IsPreview != false
                || PlayerPrefs.GetInt(PreferPartSwitchKey, 1) != 0;
            set
            {
                if (PreferPartSwitch == value) return;
                preferPartSwitch = value;
                if (PlayerApp.GetNetworkManager()?.Connections.IsPreview == false)
                {
                    PlayerPrefs.SetInt(PreferPartSwitchKey, value ? 1 : 0);
                    PlayerPrefs.Save();
                }
                PreferPartSwitchChanged?.Invoke();
            }
        }

        static string ScopePrefsKey(string scope) => PreferPartSwitchKey + "." + scope;

        public static bool GetPreferPartSwitchForScope(string scope)
        {
            if (string.IsNullOrEmpty(scope) || scope == TaskPlaylistRules.GlobalPartSwitchScope)
                return PreferPartSwitch;
            if (scopedPreferPartSwitch.TryGetValue(scope, out bool cached))
                return cached;
            if (PlayerApp.GetNetworkManager()?.Connections.IsPreview == false)
            {
                string key = ScopePrefsKey(scope);
                if (PlayerPrefs.HasKey(key))
                {
                    bool saved = PlayerPrefs.GetInt(key, 1) != 0;
                    scopedPreferPartSwitch[scope] = saved;
                    return saved;
                }
            }
            return PreferPartSwitch;
        }

        public static void SetPreferPartSwitchForScope(string scope, bool enabled)
        {
            if (string.IsNullOrEmpty(scope) || scope == TaskPlaylistRules.GlobalPartSwitchScope)
            {
                PreferPartSwitch = enabled;
                return;
            }
            bool current = GetPreferPartSwitchForScope(scope);
            scopedPreferPartSwitch[scope] = enabled;
            if (PlayerApp.GetNetworkManager()?.Connections.IsPreview == false)
            {
                PlayerPrefs.SetInt(ScopePrefsKey(scope), enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
            if (current != enabled) PreferPartSwitchChanged?.Invoke();
        }

        public string CurrentPartSwitchScope
        {
            get
            {
                var feed = CurrentPlayingFeed;
                if (!inFeed || feed == null) return TaskPlaylistRules.GlobalPartSwitchScope;
                if (HasAvmParts || feed.avmMovieId > 0)
                    return TaskPlaylistRules.ResolvePartSwitchScope("local");
                var media = feed.catalogMedia;
                string source = media?.Source ?? originalDescriptor?.Source;
                string extMode = null;
                if (string.Equals(source, ExternalSourceRules.SourceId, StringComparison.OrdinalIgnoreCase) && media != null)
                {
                    if (!ExternalSourceRules.TryParseItemUri(media.Uri, out extMode, out _, out _, out _) ||
                        string.IsNullOrEmpty(extMode))
                    {
                        extMode = PlayerApp.GetNetworkManager()?.ExternalClient?.GetMeta(media)?.ModeId;
                    }
                }
                return TaskPlaylistRules.ResolvePartSwitchScope(source, extMode);
            }
        }

        public string CurrentPartSwitchScopeLabel =>
            TaskPlaylistRules.ResolvePartSwitchScopeLabel(CurrentPartSwitchScope);

        public bool PreferPartSwitchForCurrentFeed =>
            GetPreferPartSwitchForScope(CurrentPartSwitchScope);
        internal PlaybackEndMode EndMode => endMode ??= PlayerApp.GetNetworkManager()?.Connections.IsPreview == false
            ? PlayerPrefs.GetInt(EndModeKey, 0) switch
            {
                (int)PlaybackEndMode.Next => PlaybackEndMode.Next,
                (int)PlaybackEndMode.Return => PlaybackEndMode.Return,
                _ => PlaybackEndMode.Repeat
            }
            : PlaybackEndMode.Repeat;

        internal static bool SupportsEndMode(Feed feed) => feed != null &&
            DeviceFolderRules.SupportsPlaybackEndMode(
                feed.isExternalLaunch,
                feed.catalogMedia?.Source,
                feed.sourceDescriptor?.IsBilibiliLive == true,
                feed.sourceDescriptor?.Seekable ?? feed.seekable);

        internal void CycleEndMode()
        {
            endMode = EndMode switch
            {
                PlaybackEndMode.Repeat => PlaybackEndMode.Next,
                PlaybackEndMode.Next => PlaybackEndMode.Return,
                _ => PlaybackEndMode.Repeat
            };
            if (PlayerApp.GetNetworkManager()?.Connections.IsPreview != false) return;
            PlayerPrefs.SetInt(EndModeKey, (int)EndMode);
            PlayerPrefs.Save();
        }

        NetworkManager.AvmPlayback ticket;
        double watchedSeconds, nextSave, nextHeartbeatAt, resumeSeconds;
        Coroutine compatMonitor;
        double pendingCompatResumeSeconds;
        bool activeCompatProgressive;
        TopBarPanelView topBar;
        IDisposable viewSubscription;
        readonly Dictionary<string, double> recentPositions = new();
        bool currentPartNative, currentPartMonoOverride;
        int nativeStereoLayout = 1;
        bool explicitForce2D, pendingExplicitForce2D;
        readonly StereoPartOverrideState stereoOverrideState = new StereoPartOverrideState();
        bool manualProjectionOverride => stereoOverrideState.HasPersistedOverride || stereoOverrideState.HasSessionProjection;
        bool manualStereoOverride => stereoOverrideState.HasPersistedOverride || stereoOverrideState.HasSessionLayout;
        int autoReResolveCount;
        double lastAutoReResolveAt = -1d;
        double sustainedPlaySeconds;
        bool embyPlayingReported;
        long lastEmbyTickPosMs = -1L;
        double nextEmbyProgressAt;
        string lastEmbySessionKey = "";
        bool forceRefreshNextResolve;
        double originalDescriptorResolvedAt = -1d;
        string lastAppliedQualityKey = "auto";
        int autoPanoSettleFrames;
        bool autoPanoEvaluated;
        StereoAutoDetectResult lastStereoDetectResult;
        bool aspectAutoDetectEvaluatedForCurrentDecoder;
        bool stereoPartIdentitySynced;
        string stereoSyncedMediaKey = "";
        bool hasPartMetadataDefaults;
        int partMetadataDefaultProj;
        int partMetadataDefaultLayout;
        string movieInitialFeedViewType = "";

        public const string AutoDetectFilenamePrefsKey = "ABPlayer.StereoAutoDetect.Filename";
        public const string AutoDetectAspectPrefsKey = "ABPlayer.StereoAutoDetect.AspectRatio";

        public static bool AutoDetectFilenameEnabled
        {
            get => PlayerPrefs.GetInt(AutoDetectFilenamePrefsKey, 1) != 0;
            set { PlayerPrefs.SetInt(AutoDetectFilenamePrefsKey, value ? 1 : 0); PlayerPrefs.Save(); }
        }

        public static bool AutoDetectAspectRatioEnabled
        {
            get => PlayerPrefs.GetInt(AutoDetectAspectPrefsKey, 0) != 0;
            set { PlayerPrefs.SetInt(AutoDetectAspectPrefsKey, value ? 1 : 0); PlayerPrefs.Save(); }
        }

        public static StereoAutoDetectOptions CurrentAutoDetectOptions => new StereoAutoDetectOptions
        {
            EnableFilenameDetection = AutoDetectFilenameEnabled,
            EnableAspectRatioHeuristic = AutoDetectAspectRatioEnabled,
            EnableFrameProbe = false
        };

        public StereoAutoDetectResult LastStereoDetectResult => lastStereoDetectResult;
        public bool HasManualStereoOverride => stereoOverrideState.HasAnyManualOverride;

        bool IsCurrentMediaNative => currentPartNative || (CurrentPlayingFeed?.catalogMedia?.Native == true && !currentPartMonoOverride);
        public bool IsLoadingVisual => inFeed && (resolving || (plugin && (plugin.IsLoading || plugin.resumeTransitionActive)));
        bool CanAutoFallbackTo2D() =>
            inFeed && plugin && plugin.PlaybackError != null && OrdinaryFlat && stereoFromConvertedTrack &&
            HasOriginal2DSource;
        bool CanFallbackToPcHdrCompat() =>
            inFeed && !resolving && plugin && plugin.PlaybackError != null && !stereoFromConvertedTrack &&
            originalDescriptor?.PcHdr == PcHdrRoute.Original && ReferenceEquals(plugin.ActiveDescriptor, originalDescriptor) &&
            CurrentPlayingFeed != null && ticket?.CurrentPart?.Id == originalDescriptor.AvmFileId &&
            !string.IsNullOrEmpty(ticket.CurrentPart.Url) && !IsExpiredOnlineHttpError(true);
        bool CanRetryOriginal() => inFeed && plugin && plugin.PlaybackError != null && !resolving &&
            plugin.ActiveDescriptor?.BilibiliTrialRevision == null &&
            !retriedOriginal && !stereoFromConvertedTrack && lastValidMs > 0 && CurrentPlayingFeed.seekable &&
            HasOriginal2DSource && !IsExpiredOnlineHttpError();
        bool IsExpiredOnlineHttpError(bool includeUnauthorized = false)
        {
            string code = plugin ? plugin.LastPlaybackErrorCode : null;
            if (string.IsNullOrEmpty(code)) return false;
            return code.IndexOf("HTTP_403", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   code.IndexOf("HTTP_410", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   code.IndexOf("HTTP_404", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   (includeUnauthorized && code.IndexOf("HTTP_401", StringComparison.OrdinalIgnoreCase) >= 0);
        }
        bool CanAutoReResolveExpiredOnline()
        {
            if (!inFeed || !plugin || plugin.PlaybackError == null || resolving ||
                plugin.ActiveDescriptor?.BilibiliTrialRevision != null ||
                CurrentPlayingFeed == null || CurrentPlayingFeed.isExternalLaunch ||
                PlaybackSourceResolverRegistry.Current == null)
                return false;
            string src = CurrentPlayingFeed.catalogMedia?.Source;
            if (src == "bilibili")
                return originalDescriptor?.IsBilibiliLive == true
                    ? autoReResolveCount < 2 && playIntent && suspended == Suspension.None
                    : autoReResolveCount < 1 && IsExpiredOnlineHttpError(false);
            if (!RemoteMediaRules.IsRemoteMediaSource(src))
                return false;
            bool is401 = (plugin.LastPlaybackErrorCode ?? "").IndexOf("HTTP_401", StringComparison.OrdinalIgnoreCase) >= 0;
            if (is401)
            {
                if (src == RemoteMediaRules.CloudDriveSourceId &&
                    PlayerApp.GetNetworkManager()?.CloudClient?.IsTokenAuthForUri(CurrentPlayingFeed.catalogMedia?.Uri) != true)
                    return false;
            }
            else if (!IsExpiredOnlineHttpError(false))
            {
                return false;
            }
            double since = lastAutoReResolveAt > 0d ? Time.realtimeSinceStartupAsDouble - lastAutoReResolveAt : double.PositiveInfinity;
            return RemoteMediaRules.CanAutoReResolve(autoReResolveCount, since, sustainedPlaySeconds, out _);
        }
        internal bool PlaybackFinished => reachedEnd;
        public bool HasTerminalPlaybackError =>
            // A previous HTTP error stays on the decoder while the replacement URL is resolving.
            inFeed && !resolving && plugin && !string.IsNullOrEmpty(plugin.PlaybackError) && !CanAutoFallbackTo2D() &&
            !CanFallbackToPcHdrCompat() && !CanAutoReResolveExpiredOnline() && !CanRetryOriginal();

        internal bool CanOfferBilibiliCompatibility
        {
            get
            {
                if (!HasTerminalPlaybackError || stereoFromConvertedTrack ||
                    CurrentPlayingFeed?.catalogMedia?.Source != "bilibili" || CurrentPlayingFeed.isExternalLaunch ||
                    CurrentPlayingFeed.avmMovieId > 0 || originalDescriptor?.IsBilibiliDash != true ||
                    !ReferenceEquals(originalDescriptor, plugin.ActiveDescriptor)) return false;
                string reason = plugin.LastPlaybackErrorCode;
                return (reason == "HTTP_403" || reason == "HTTP_567" ||
                        reason.StartsWith("HTTP_403:", StringComparison.Ordinal) ||
                        reason.StartsWith("HTTP_567:", StringComparison.Ordinal)) &&
                    !BilibiliPlaybackSettings.OverseasCompatibility;
            }
        }

        internal void RetryBilibiliCompatibility()
        {
            if (!CanOfferBilibiliCompatibility) return;
            resumeSeconds = requestedResume = RecoveryMs / 1000d;
            playIntent = true;
            OpenDescriptorDecoder(originalDescriptor.ForBilibiliTrial());
        }
        static string FormatPartLabel(int index) => $"Part {index + 1}";
        static bool HasPartPagePrefix(string raw, int page)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            return raw.StartsWith($"P{page}", StringComparison.OrdinalIgnoreCase) ||
                   raw.StartsWith($"第{page}", StringComparison.Ordinal);
        }
        static string FormatOnlinePartLabel(PlaybackPartInfo part, int index)
        {
            int page = part != null && part.Page > 0 ? part.Page : (index + 1);
            string raw = part?.Label?.Trim() ?? "";
            if (part?.PgcSection != null)
            {
                if (part.PgcSection.Length > 0)
                    return (part.PgcSection == "预告" ? "预告" : "附加") + page;
                int space = raw.IndexOf(' ');
                string number = space > 0 ? raw.Substring(0, space) : raw;
                return number.Length is > 0 and <= 6 ? number : $"第{page}集";
            }
            if (string.IsNullOrEmpty(raw)) return $"P{page}";
            if (HasPartPagePrefix(raw, page))
                return raw.Length > 14 ? raw.Substring(0, 14) + "…" : raw;
            if (raw.Length > 12) raw = raw.Substring(0, 12) + "…";
            return $"P{page} {raw}";
        }
        public bool GetPartSummary(int index, out string title, out double durationSec)
        {
            title = "";
            durationSec = 0d;
            if (index < 0) return false;
            if (HasAvmParts)
            {
                if (index >= ticket.Parts.Count) return false;
                var part = ticket.Parts[index];
                string file = !string.IsNullOrWhiteSpace(part?.Filename) ? $" · {part.Filename.Trim()}" : "";
                title = FormatPartLabel(index) + file;
                return true;
            }
            if (index < onlineParts.Count)
            {
                var part = onlineParts[index];
                int page = part != null && part.Page > 0 ? part.Page : (index + 1);
                string raw = part?.Label?.Trim() ?? "";
                if (string.IsNullOrEmpty(raw))
                    title = $"P{page}";
                else if (part?.PgcSection != null || HasPartPagePrefix(raw, page))
                    title = raw;
                else
                    title = $"P{page} {raw}";
                durationSec = part != null && part.DurationSeconds > 0 ? part.DurationSeconds : 0d;
                return true;
            }
            return false;
        }

        void SetOnlineParts(IReadOnlyList<PlaybackPartInfo> parts, long activeCid, int activePage)
        {
            onlineParts.Clear();
            onlinePartIndex = -1;
            pendingPartIndex = -1;
            if (parts != null && parts.Count > 0)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    if (parts[i] != null) onlineParts.Add(parts[i]);
                }
                if (activeCid > 0)
                    onlinePartIndex = onlineParts.FindIndex(p => p.Cid == activeCid);
                if (onlinePartIndex < 0 && activePage > 0)
                    onlinePartIndex = onlineParts.FindIndex(p => p.Page == activePage);
                if (onlinePartIndex < 0 && onlineParts.Count > 0)
                    onlinePartIndex = 0;
            }
            SyncPartLabelsAndNotify();
        }

        void SyncPartLabelsAndNotify()
        {
            partLabels.Clear();
            PartsChanged?.Invoke();
        }
        static string ResumeKey(string id) => "ABPlayer.Catalog.Resume." + Hash128.Compute(id ?? "");
        string CurrentPerVideoMediaKey(Feed feed, PlaybackSourceDescriptor descriptor = null, string avmLibraryId = null, int avmFileIdOverride = 0)
        {
            if (feed == null) return "";
            int movieId = feed.avmMovieId > 0 ? feed.avmMovieId : (feed.catalogMedia?.MovieId ?? 0);
            if (movieId > 0)
            {
                string libId = !string.IsNullOrEmpty(avmLibraryId)
                    ? avmLibraryId
                    : (!string.IsNullOrEmpty(ticket?.LibraryId)
                        ? ticket.LibraryId
                        : (!string.IsNullOrEmpty(feed.catalogMedia?.LibraryId)
                            ? feed.catalogMedia.LibraryId
                            : (PlayerApp.GetNetworkManager()?.avmOrigin ?? "")));
                int fileId = avmFileIdOverride > 0
                    ? avmFileIdOverride
                    : (feed.avmFileId > 0 ? feed.avmFileId : (feed.catalogMedia?.FileId ?? 0));
                return "avm:" + libId + ":" + movieId.ToString() + ":" + fileId.ToString();
            }
            // Emby identifies an episode by server and item. Its position in a playlist can change.
            var desc = descriptor ?? originalDescriptor ?? feed.sourceDescriptor;
            if (desc?.Source == RemoteMediaRules.EmbySourceId && !string.IsNullOrEmpty(desc.ContentKey))
                return desc.ContentKey;
            if (feed.catalogMedia?.Source == RemoteMediaRules.EmbySourceId)
                return feed.catalogMedia.CanonicalKey;
            return CurrentResumeIdentity(feed, descriptor);
        }

        string CurrentResumeIdentity(Feed feed, PlaybackSourceDescriptor descriptor = null)
        {
            var desc = descriptor ?? originalDescriptor ?? feed?.sourceDescriptor;
            if (feed != null && feed.isExternalLaunch)
            {
                string extUrl = !string.IsNullOrWhiteSpace(desc?.PrimaryVideoUrl)
                    ? desc.PrimaryVideoUrl
                    : (!string.IsNullOrWhiteSpace(originalUrl) ? originalUrl : feed.video_url);
                return DeviceFolderRules.ExternalLocalResumeId(extUrl);
            }
            if (desc != null && !string.IsNullOrWhiteSpace(desc.ContentKey))
            {
                string baseKey = desc.ContentKey.Trim();
                if (desc.Cid > 0) return baseKey + ":cid:" + desc.Cid;
                if (desc.PartPage > 1) return baseKey + ":p:" + desc.PartPage;
                return baseKey;
            }
            if (feed?.catalogMedia != null && !string.IsNullOrWhiteSpace(feed.catalogMedia.CanonicalKey))
            {
                string canonical = feed.catalogMedia.CanonicalKey;
                if (feed.bilibiliCid > 0) return canonical + ":cid:" + feed.bilibiliCid;
                if (feed.requestedPart > 1) return canonical + ":p:" + feed.requestedPart;
                return canonical;
            }
            return feed?.uuid ?? "";
        }
        double requestedResume;
        bool playIntent;
        [Flags] enum Suspension { None = 0, Application = 1, Window = 2, Vr = 4, Input = 8, Unmounted = 16 }
        Suspension suspended;

        // Decoder activity can drop during buffering, seeking or track swaps without a user pause.
        internal bool HasPlaybackIntent => inFeed && playIntent;
        internal bool IsSuspended => suspended != Suspension.None;

        void Awake()
        {
            plugin = FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            PlaybackControlsController.EnsureCreated(this, plugin, topBar);
        }

        void Start()
        {
            plugin.OnPlaybackEndedEvent.AddListener(OnPartEnded);
            plugin.TrackSwitchCommitted += OnTrackCommitted;
            plugin.PlaybackRequested += DecoderOpened;
            plugin.VideoDimensionsChanged += OnPluginVideoDimensionsChanged;
            plugin.ChromaKeyChanged += OnPluginChromaKeyChanged;
            plugin.RvmMattingChanged += OnPluginRvmMattingChanged;
            plugin.HdrStateChanged += OnPluginHdrStateChanged;
            viewSubscription = PlayerApp.GetViewModel()?.CurrentView.Subscribe(view =>
            {
                if (view?.IsFeedStream != true && inFeed) PauseOnLeaveFeedView();
            });
        }

        void OnEnable()
        {
            OVRManager.InputFocusLost += InputLost;
            OVRManager.InputFocusAcquired += InputAcquired;
            OVRManager.VrFocusLost += VrLost;
            OVRManager.VrFocusAcquired += VrAcquired;
            OVRManager.HMDUnmounted += Unmounted;
            OVRManager.HMDMounted += Mounted;
        }

        void OnDisable()
        {
            OVRManager.InputFocusLost -= InputLost;
            OVRManager.InputFocusAcquired -= InputAcquired;
            OVRManager.VrFocusLost -= VrLost;
            OVRManager.VrFocusAcquired -= VrAcquired;
            OVRManager.HMDUnmounted -= Unmounted;
            OVRManager.HMDMounted -= Mounted;
        }

        void InputLost() => SetSuspension(Suspension.Input, true);
        void InputAcquired() => SetSuspension(Suspension.Input, false);
        void VrLost() => SetSuspension(Suspension.Vr, true);
        void VrAcquired() => SetSuspension(Suspension.Vr, false);
        void Unmounted() => SetSuspension(Suspension.Unmounted, true);
        void Mounted() => SetSuspension(Suspension.Unmounted, false);
        void OnApplicationPause(bool paused) { if (paused) { FlushPendingPrefs(); PerVideoSettingsStore.Instance.Flush(); } SetSuspension(Suspension.Application, paused); }
        void OnApplicationFocus(bool focus) => SetSuspension(Suspension.Window, !focus);

        void SetSuspension(Suspension reason, bool active)
        {
            if (Application.platform != RuntimePlatform.Android) return;
            bool wasSuspended = suspended != Suspension.None;
            suspended = active ? suspended | reason : suspended & ~reason;
            bool stop = suspended != Suspension.None;
            if (stop == wasSuspended) return;
            ABPlayer.Interaction.CommonData.GetInputDetector()?.SetSuspended(stop);
            if (!inFeed || !plugin) return;
            if (stop)
            {
                PlaybackControlsController.Instance?.CancelHoldSpeed(requireRelease: true);
                SaveProgress();
                plugin.Pause();
            }
            else if (playIntent && !resolving && !reachedEnd && plugin.PlaybackError == null) plugin.Play();
        }

        const string ResumeIndexKey = "ABPlayer.Catalog.ResumeIndex";
        const int MaxResumeKeys = 60;
        static void TrackResumeKey(string key, bool remove)
        {
            var raw = PlayerPrefs.GetString(ResumeIndexKey, "");
            var list = string.IsNullOrEmpty(raw) ? new List<string>() : new List<string>(raw.Split('\n'));
            list.RemoveAll(s => string.IsNullOrEmpty(s) || s == key);
            if (!remove) list.Add(key);
            while (list.Count > MaxResumeKeys)
            {
                PlayerPrefs.DeleteKey(list[0]);
                list.RemoveAt(0);
            }
            PlayerPrefs.SetString(ResumeIndexKey, string.Join("\n", list));
        }

        void Update()
        {
            PerVideoSettingsStore.Instance.Tick(Time.realtimeSinceStartupAsDouble);
            if (pendingPrefsFlushAt >= 0 && Time.realtimeSinceStartupAsDouble >= pendingPrefsFlushAt)
                FlushPendingPrefs();
            if (refresh2D != null) return;
            if (inFeed) TickAdjacentPreload();
            if (inFeed) TickFlatPlayback();
            if (CanAutoFallbackTo2D())
            {
                PcFailed(PlaybackEvent.Error);
                return;
            }
            if (CanFallbackToPcHdrCompat())
            {
                resumeSeconds = requestedResume = RecoveryMs / 1000d;
                ClearLocalConversion();
                originalUrl = ticket.CurrentPart.Url;
                originalDescriptor = BuildAvmDescriptor(CurrentPlayingFeed, ticket, originalUrl);
                OpenOriginalDescriptorWithCompat();
                topBar?.ShowFeedback("HDR 原片无法直放，已切换电脑兼容流", 3f);
                return;
            }
            if (CanRetryOriginal())
            {
                // Re-open at most once per part. Keep its manual layout and bypass the failing PC cache.
                retriedOriginal = autoFallback2DUsed = true;
                resumeSeconds = requestedResume = RecoveryMs / 1000d;
                ClearLocalConversion();
                if (originalDescriptor?.HasVideo == true) OpenOriginalDescriptorWithCompat();
                else OpenDecoder(originalUrl);
                return;
            }
            if (CanAutoReResolveExpiredOnline())
            {
                double nowRt = Time.realtimeSinceStartupAsDouble;
                if (RemoteMediaRules.IsRemoteMediaSource(CurrentPlayingFeed?.catalogMedia?.Source) &&
                    sustainedPlaySeconds >= RemoteMediaRules.AutoReResolveResetSeconds)
                    autoReResolveCount = 0;
                autoReResolveCount++;
                lastAutoReResolveAt = nowRt;
                sustainedPlaySeconds = 0d;
                switching = converting = false;
                ClearJumpStartHint();
                if (monitor != null) { StopCoroutine(monitor); monitor = null; }
                StopCompatMonitor();
                plugin.CancelSecondaryTrack();
                bool live = originalDescriptor?.IsBilibiliLive == true;
                double resumeAt = live ? 0d : RecoveryMs / 1000d;
                if (!live)
                {
                    if (CurrentPlayingFeed?.catalogMedia?.Source == "bilibili")
                        PlayerApp.GetNetworkManager()?.Catalog?.Bilibili?.InvalidateDashCache(originalDescriptor?.Bvid ?? "", CurrentPartCid);
                    CurrentPlayingFeed.sourceDescriptor = null;
                }
                selection++;
                resolving = true;
                RefreshPlaybackState();
                topBar?.ShowFeedback(live ? $"直播断开，正在重连（{autoReResolveCount}/2）" : "播放地址已过期，正在自动刷新…", 2.4f);
                StartCoroutine(ReResolveExpiredOnlineSource(selection, CurrentPlayingFeed, CurrentPartPage,
                    live ? originalDescriptor.LivePreference : plugin.CurrentQualityKey ?? "auto", resumeAt));
                return;
            }
            if (plugin && plugin.PlaybackError != null && (switching || converting))
            {
                switching = converting = false;
                ClearJumpStartHint();
                if (monitor != null) { StopCoroutine(monitor); monitor = null; }
                StopCompatMonitor();
                plugin.CancelSecondaryTrack();
            }
            else if (plugin && plugin.PlaybackError != null && activeCompatProgressive)
            {
                StopCompatMonitor();
            }
            else if (switching && !IsCurrentMediaNative && plugin && plugin.SecondaryError != null)
            {
                ClearLocalConversion();
                PcFailed(PlaybackEvent.TrackFailed);
            }
            if (!inFeed || suspended != Suspension.None || !plugin.HasFrame) return;
            if (plugin.ActiveDescriptor?.BilibiliTrialRevision is int revision &&
                !resolving && !plugin.resumeTransitionActive && plugin.PlaybackError == null)
            {
                plugin.ActiveDescriptor.BilibiliTrialRevision = null;
                // A later manual settings change takes precedence over a pending retry.
                if (revision == BilibiliPlaybackSettings.Revision)
                {
                    BilibiliPlaybackSettings.OverseasCompatibility = true;
                    topBar?.ShowFeedback("已开启 B站海外兼容模式，可在设置中关闭", 3f);
                }
            }
            if (!plugin.resumeTransitionActive && !autoPanoEvaluated)
            {
                bool transitionOwnsPano = CatalogHomeView.Instance?.Presentation?.DrivesVideo == true;
                if (!transitionOwnsPano)
                {
                    if (autoPanoSettleFrames++ >= 1)
                    {
                        bool shouldEnter = StereoAutoDetectRules.ShouldAutoEnterPano(
                            (int)plugin.Projection, PreferFlatPreviewForCurrentFeed, plugin.IsPanoMode.Value, autoPanoEvaluated);
                        autoPanoEvaluated = true;
                        var pano = PlayerApp.GetPanoModeController();
                        if (pano && shouldEnter)
                        {
                            pano.EnterPanoMode();
                        }
                    }
                }
            }
            if (resumeSeconds > 0 && plugin.currentTrackedDurationMs > 0 && plugin.CanSeek)
            {
                plugin.SeekToPositionForResume((float)(resumeSeconds * 1000 / plugin.currentTrackedDurationMs));
                resumeSeconds = 0;
            }
            if (!plugin.resumeTransitionActive)
                PlaybackControlsController.Instance?.TickPendingEndedAbLoop(plugin.PositionMs, plugin.CanSeek);
            if (!plugin.IsPlaying.Value || plugin.resumeTransitionActive) return;
            double dt = Math.Min(Time.unscaledDeltaTime, 1);
            watchedSeconds += dt;
            if (plugin.PlaybackError == null) sustainedPlaySeconds += dt;
            bool startedFreshForSkip = requestedResume <= 5.0 && resumeSeconds <= 0.0;
            PlaybackControlsController.Instance?.TickPlayback(
                plugin.PositionMs,
                plugin.EffectivePositionMs,
                plugin.currentTrackedDurationMs,
                plugin.IsPlaying.Value,
                plugin.CanSeek,
                originalDescriptor?.IsBilibiliLive == true,
                startedFreshForSkip);
            double now = Time.realtimeSinceStartupAsDouble;
            if (originalDescriptor?.IsBilibiliLive == true)
            {
                if (now - originalDescriptorResolvedAt >= 30d) autoReResolveCount = 0;
                return;
            }
            TickEmbySessionReporting(now);
            if (now >= nextHeartbeatAt)
            {
                ReportBilibiliHeartbeat();
                nextHeartbeatAt = now + 15d;
            }
            if (now < nextSave) return;
            SaveProgress(flushDisk: false);
            nextSave = now + 5d;
        }

        IEnumerator ReResolveExpiredOnlineSource(int version, Feed feed, int partPage, string preferredQuality, double resumeAtSec)
        {
            if (originalDescriptor?.IsBilibiliLive == true)
            {
                yield return new WaitForSecondsRealtime(autoReResolveCount == 1 ? 1f : 3f);
                if (version != selection || !inFeed || !ReferenceEquals(CurrentPlayingFeed, feed)) yield break;
            }
            var resolver = PlaybackSourceResolverRegistry.Current;
            if (resolver == null || feed?.catalogMedia == null)
            {
                if (version == selection)
                {
                    resolving = false;
                    RefreshPlaybackState();
                }
                yield break;
            }
            PlaybackSourceDescriptor refreshed = null;
            yield return resolver.ResolveOnlineSource(feed.catalogMedia, partPage, preferredQuality, d => refreshed = d, forceRefresh: true);
            if (version != selection || !inFeed || !ReferenceEquals(CurrentPlayingFeed, feed)) yield break;
            resolving = false;
            if (refreshed == null || !string.IsNullOrEmpty(refreshed.Error) || !refreshed.HasVideo || !IsDescriptorFreshForCurrentAuth(refreshed))
            {
                if (refreshed?.LiveUnavailable == true) autoReResolveCount = 2;
                plugin?.Fail(string.IsNullOrEmpty(refreshed?.Error) ? "刷新播放地址失败" : refreshed.Error);
                RefreshPlaybackState();
                yield break;
            }
            ApplyResolvedDescriptor(feed, refreshed, preserveExistingParts: true);
            resumeSeconds = requestedResume = resumeAtSec > 0.5 ? resumeAtSec : 0d;
            OpenDescriptorDecoder(refreshed);
        }

        void ReportBilibiliHeartbeat(long overridePlayedSeconds = -1L)
        {
            if (originalDescriptor?.IsBilibiliLive == true) return;
            var feed = CurrentPlayingFeed;
            if (feed == null || feed.avmMovieId > 0 || feed.isExternalLaunch || resolving) return;
            if (overridePlayedSeconds < 0L)
            {
                if (!plugin || !plugin.HasFrame || plugin.resumeTransitionActive || resumeSeconds > 0d)
                    return;
                if (watchedSeconds <= 0.2d && plugin.PositionMs <= 0L)
                    return;
            }
            var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bili == null || !bili.LoggedIn) return;
            long aid = originalDescriptor != null && originalDescriptor.Aid > 0L ? originalDescriptor.Aid : feed.bilibiliAid;
            long cid = CurrentPartCid;
            if (aid <= 0L || cid <= 0L) return;
            long epId = originalDescriptor?.BilibiliEpisodeId ?? 0L;
            if (epId <= 0L && onlinePartIndex >= 0 && onlinePartIndex < onlineParts.Count)
                epId = onlineParts[onlinePartIndex].EpisodeId;
            long seasonId = originalDescriptor?.BilibiliSeasonId ?? 0L;
            long playedSec = overridePlayedSeconds >= 0L
                ? overridePlayedSeconds
                : (plugin ? Math.Max(0L, plugin.PositionMs / 1000L) : 0L);
            StartCoroutine(bili.ReportPlaybackHeartbeat(aid, cid, playedSec, epId, seasonId));
        }

        bool resumePrefsDirty;
        double pendingPrefsFlushAt = -1;
        void FlushPendingPrefs()
        {
            pendingPrefsFlushAt = -1;
            if (!resumePrefsDirty) return;
            bool persist = PlayerApp.GetNetworkManager()?.Connections.IsPreview == false;
            if (persist) PlayerPrefs.Save();
            resumePrefsDirty = false;
        }
        double ResolveAvmPositionForSave()
        {
            if (resumeSeconds > 0 || pendingCompatResumeSeconds > 0 ||
                (plugin && (plugin.resumeTransitionActive ||
                    plugin.LastResumeOutcome == "failed" ||
                    plugin.LastResumeOutcome == "timeout")))
                return requestedResume;
            return plugin ? plugin.PositionMs / 1000d : 0d;
        }

        void SaveProgress(bool ended = false, bool finished = false, bool flushDisk = true)
        {
            // PlaySingleMedia and PlayFeed also close a departing session on manual switches.
            if (reachedEnd && !finished) return;
            if (originalDescriptor?.IsBilibiliLive == true) return;
            if (ticket == null)
            {
                if (CurrentPlayingFeed == null || CurrentPlayingFeed.avmMovieId > 0) return;
                if (ended || finished)
                {
                    long finalSec = finished && plugin && plugin.currentTrackedDurationMs > 0
                        ? Math.Max(0L, plugin.currentTrackedDurationMs / 1000L)
                        : -1L;
                    ReportBilibiliHeartbeat(finalSec);
                    ReportEmbyStopped(finished && plugin && plugin.currentTrackedDurationMs > 0 ? plugin.currentTrackedDurationMs : (plugin ? plugin.PositionMs : 0L));
                }
                if (CurrentPlayingFeed.isExternalLaunch &&
                    string.IsNullOrEmpty(DeviceFolderRules.ExternalLocalResumeId(originalUrl))) return;
                string resumeId = CurrentResumeIdentity(CurrentPlayingFeed);
                if (string.IsNullOrEmpty(resumeId) || resumeId.StartsWith("ext:", StringComparison.Ordinal)) return;
                string key = ResumeKey(resumeId);
                bool persist = PlayerApp.GetNetworkManager()?.Connections.IsPreview == false;
                if (finished)
                {
                    bool hadKey = persist && PlayerPrefs.HasKey(key);
                    recentPositions.Remove(key);
                    if (hadKey) { PlayerPrefs.DeleteKey(key); TrackResumeKey(key, true); resumePrefsDirty = true; }
                }
                else if (!reachedEnd && plugin.HasFrame && !plugin.resumeTransitionActive && resumeSeconds <= 0 &&
                         plugin.PositionMs > 0 && plugin.PositionMs < plugin.currentTrackedDurationMs)
                {
                    double sec = plugin.PositionMs / 1000d;
                    recentPositions[key] = sec;
                    if (persist) { PlayerPrefs.SetFloat(key, (float)sec); TrackResumeKey(key, false); resumePrefsDirty = true; }
                }
                if (persist && flushDisk && resumePrefsDirty) { PlayerPrefs.Save(); resumePrefsDirty = false; }
                return;
            }
            if (ticket.SessionClosed)
            {
                if (ended)
                {
                    ticket = null;
                    SyncPartLabelsAndNotify();
                }
                return;
            }
            double position = ResolveAvmPositionForSave();
            double watched = watchedSeconds > 0 ? watchedSeconds : (ended && position > 1 ? 0.2 : 0);
            PlayerApp.GetNetworkManager()?.SavePlayback(ticket, position,
                plugin.currentTrackedDurationMs / 1000d, watched, ended, finished);
            if (ended)
            {
                ticket = null;
                SyncPartLabelsAndNotify();
            }
        }

        void CloseCurrentAvmPartSession(bool finishedPart)
        {
            if (ticket == null || ticket.SessionClosed) return;
            double position = ResolveAvmPositionForSave();
            double duration = plugin ? plugin.currentTrackedDurationMs / 1000d : 0d;
            if (finishedPart && duration > 0d) position = duration;
            double watched = watchedSeconds > 0 ? watchedSeconds : (position > 1 ? 0.2 : 0);
            PlayerApp.GetNetworkManager()?.SavePlayback(ticket, position, duration, watched, ended: true, finished: false);
        }

        void OnPartEnded()
        {
            if (!inFeed || reachedEnd || CurrentPlayingFeed == null || !plugin ||
                plugin.PlaybackError != null || pendingPartIndex >= 0) return;
            if (CurrentPlayingFeed.isCalibrationDemo && plugin.HasFrame)
            {
                reachedEnd = false;
                playIntent = true;
                plugin.SeekToPosition(0f);
                plugin.Play();
                return;
            }
            if (originalDescriptor?.IsBilibiliLive == true)
            {
                plugin.Fail("直播已中断");
                return;
            }
            if ((CurrentPlayingFeed?.catalogMedia?.Source == ExternalSourceRules.SourceId ||
                 RemoteMediaRules.IsRemoteMediaSource(CurrentPlayingFeed?.catalogMedia?.Source)) &&
                onlineParts.Count > 1 && !plugin.HasFrame)
            {
                // An empty stream or failed initial seek must not consume the whole route.
                plugin.Fail("本集未能起播，请重试或手动选集");
                return;
            }
            if (!plugin.HasFrame)
            {
                plugin.Fail("视频未能起播，请重试");
                return;
            }
            if (PlaybackControlsController.Instance?.TryHandleAbLoopOnPlaybackEnded(plugin.currentTrackedDurationMs) == true)
                return;
            CompleteCurrentPlayback(fromOutroSkip: false, out _);
        }

        internal bool TryCompleteForOutroSkip(out string feedback)
        {
            feedback = "";
            if (!inFeed || reachedEnd || CurrentPlayingFeed == null || !plugin || !plugin.HasFrame ||
                plugin.PlaybackError != null || resolving || pendingPartIndex >= 0 ||
                originalDescriptor?.IsBilibiliLive == true || CurrentPlayingFeed.isCalibrationDemo)
                return false;
            return CompleteCurrentPlayback(fromOutroSkip: true, out feedback);
        }

        bool CompleteCurrentPlayback(bool fromOutroSkip, out string feedback)
        {
            feedback = "";
            var mode = SupportsEndMode(CurrentPlayingFeed) ? EndMode : PlaybackEndMode.Return;
            if (mode == PlaybackEndMode.Repeat)
            {
                // Preserve active AVM / PC folder playback ticket when repeating in place.
                SaveProgress(ended: ticket == null, finished: true, flushDisk: false);
                RepeatCurrentPart();
                feedback = fromOutroSkip ? "已自动跳过片尾 · 重播" : "";
                return true;
            }
            if (HasAvmParts && ticket.Index + 1 < ticket.Parts.Count)
            {
                if (SwitchPartCore(ticket.Index + 1, fromPartEnded: true))
                {
                    feedback = fromOutroSkip ? "已自动跳过片尾 · 下一集" : "";
                    return true;
                }
            }
            else if (HasNextOnlinePart)
            {
                if (SwitchPartCore(onlinePartIndex + 1, fromPartEnded: true))
                {
                    feedback = fromOutroSkip ? "已自动跳过片尾 · 下一集" : "";
                    return true;
                }
            }
            reachedEnd = true;
            SaveProgress(true, true);
            if (mode == PlaybackEndMode.Next)
            {
                feedback = fromOutroSkip ? "已自动跳过片尾 · 下一部" : "";
                StartCoroutine(AdvanceAfterEnd(selection));
                return true;
            }
            feedback = fromOutroSkip ? "已自动跳过片尾" : "";
            PlayerApp.GetViewModel()?.ExitPlayback();
            return true;
        }

        void RepeatCurrentPart()
        {
            reachedEnd = false;
            watchedSeconds = resumeSeconds = requestedResume = 0d;
            nextHeartbeatAt = Time.realtimeSinceStartupAsDouble + 15d;
            nextSave = Time.realtimeSinceStartupAsDouble + 5d;
            // Keep the selected part, decoder, playback speed and current 3D track.
            plugin.RestartFromBeginning();
            PlaybackControlsController.Instance?.OnPlaybackRepeated();
            if (playIntent && suspended == Suspension.None) plugin.Play();
        }

        public bool SwitchPart(int index) => SwitchPartCore(index, fromPartEnded: false);

        bool SwitchPartCore(int index, bool fromPartEnded)
        {
            if (!inFeed || CurrentPlayingFeed == null || !plugin)
                return false;
            if (HasAvmParts)
            {
                if (index < 0 || index >= ticket.Parts.Count) return false;
                if (pendingPartIndex >= 0
                    ? index == pendingPartIndex
                    : (index == ticket.Index && !reachedEnd && plugin.PlaybackError == null))
                    return false;

                var part = ticket.Parts[index];
                var catalog = PlayerApp.GetNetworkManager();
                if (part == null || !catalog || CurrentPlayingFeed.avmMovieId <= 0 || part.Id <= 0)
                    return false;

                if (pendingPartIndex < 0 && (fromPartEnded || watchedSeconds > 0 || plugin.HasFrame))
                    CloseCurrentAvmPartSession(finishedPart: fromPartEnded);

                CancelResolution();
                pendingPartIndex = index;
                autoReResolveCount = 0;
            lastAutoReResolveAt = -1d;
            sustainedPlaySeconds = 0d;
            embyPlayingReported = false;
            lastEmbyTickPosMs = -1L;
            lastEmbySessionKey = "";
                ClearLocalConversion();
                autoFallback2DUsed = false;

                reachedEnd = false;
                playIntent = true;
                resumeSeconds = requestedResume = 0d;
                watchedSeconds = 0d;
                nextSave = Time.realtimeSinceStartupAsDouble + 5d;
                plugin.BeginSelection(CurrentPlayingFeed.uuid);
                plugin.SetSeekAvailable(false);
                stereoPartIdentitySynced = false;
                stereoSyncedMediaKey = "";
                PlaybackControlsController.Instance?.OnFeedSelected(
                    CurrentPlayingFeed,
                    CurrentPerVideoMediaKey(CurrentPlayingFeed, null, ticket?.LibraryId, part.Id),
                    null,
                    ticket?.LibraryId ?? "",
                    part.Filename ?? "",
                    CurrentPlayingFeed.catalogMedia?.IsPcFile == true,
                    !string.IsNullOrEmpty(ticket?.FolderId) ? ticket.FolderId : (CurrentPlayingFeed.catalogMedia?.IsPcFile == true ? (CurrentPlayingFeed.catalogMedia.Value ?? "") : ""));
                resolving = true;
                RefreshPlaybackState();
                SyncPartLabelsAndNotify();
                StartCoroutine(ResolveAndSwitchPart(selection, index, part.Id, fromPartEnded));
                return true;
            }

            if (onlineParts.Count == 0 || index < 0 || index >= onlineParts.Count)
                return false;
            if (pendingPartIndex >= 0
                ? index == pendingPartIndex
                : (index == onlinePartIndex && !reachedEnd && plugin.PlaybackError == null))
                return false;

            var targetPart = onlineParts[index];
            if (targetPart == null) return false;

            if (pendingPartIndex < 0)
            {
                if (fromPartEnded)
                    SaveProgress(ended: true, finished: true, flushDisk: false);
                else if (watchedSeconds > 0 || plugin.HasFrame)
                {
                    ReportBilibiliHeartbeat();
                    ReportEmbyStopped(plugin ? plugin.PositionMs : 0L);
                    SaveProgress(ended: false, finished: false, flushDisk: false);
                }
            }

            CancelResolution();
            pendingPartIndex = index;
            autoReResolveCount = 0;
            lastAutoReResolveAt = -1d;
            sustainedPlaySeconds = 0d;
            embyPlayingReported = false;
            lastEmbyTickPosMs = -1L;
            lastEmbySessionKey = "";
            ClearLocalConversion();
            autoFallback2DUsed = false;

            currentPartNative = false;
            currentPartMonoOverride = false;
            reachedEnd = false;
            playIntent = true;
            bool keepPc3D = stereoFromConvertedTrack && stereo && !explicitForce2D;
            if (stereoFromConvertedTrack)
            {
                stereo = false;
                stereoFromConvertedTrack = false;
                CurrentPlayingFeed.startStereo = false;
                CurrentPlayingFeed.stereo_mode = "mono";
                plugin.SetStereoLayout(0);
            }
            resumeSeconds = requestedResume = 0d;
            watchedSeconds = 0d;
            nextSave = Time.realtimeSinceStartupAsDouble + 5d;
            nextHeartbeatAt = Time.realtimeSinceStartupAsDouble + 15d;
            plugin.BeginSelection(CurrentPlayingFeed.uuid);
            plugin.SetSeekAvailable(false);
            stereoPartIdentitySynced = false;
            stereoSyncedMediaKey = "";
            PlaybackControlsController.Instance?.PrepareForMediaSwitch(requireHoldRelease: true);
            resolving = true;
            RefreshPlaybackState();
            SyncPartLabelsAndNotify();
            StartCoroutine(ResolveAndSwitchOnlinePart(selection, index, targetPart, fromPartEnded, keepPc3D));
            return true;
        }

        IEnumerator ResolveAndSwitchOnlinePart(int version, int targetIndex, PlaybackPartInfo targetPart, bool fromPartEnded, bool keepPc3D)
        {
            var feed = CurrentPlayingFeed;
            var resolver = PlaybackSourceResolverRegistry.Current;
            PlaybackSourceDescriptor resolved = null;
            int reqPage = targetPart != null && targetPart.Page > 0 ? targetPart.Page : (targetIndex + 1);
            if (resolver != null && feed?.catalogMedia != null)
            {
                // Episode IDs survive reordering and new releases. Only ordinary
                // multi-part videos use a positional page as their stream identity.
                bool pgc = targetPart?.EpisodeId > 0 && feed.catalogMedia.Source == "bilibili";
                var media = pgc ? ResolvePartScopedMedia(feed.catalogMedia, targetPart) : feed.catalogMedia;
                int page = pgc ? 0 : reqPage;
                string quality = plugin?.CurrentQualityKey ?? "auto";
                if (preloadMediaKey != null)
                {
                    yield return TryConsumePreloadedOnlineSource(media, page, quality, d => resolved = d);
                    if (version != selection || !inFeed) yield break;
                }
                if (resolved == null)
                    yield return resolver.ResolveOnlineSource(media, page, quality, d => resolved = d);
                if (pgc && resolved?.HasVideo == true && resolved.BilibiliEpisodeId != targetPart.EpisodeId)
                    resolved.Error = "分集列表已变化，请重新选集";
            }
            else if (targetPart != null && !string.IsNullOrEmpty(targetPart.Url))
            {
                resolved = PlaybackSourceDescriptor.FromSingleUrl(
                    feed?.uuid ?? "", feed?.catalogMedia?.Source ?? "online", targetPart.Url,
                    bypassCache: true);
                resolved.PartPage = reqPage;
                resolved.Cid = targetPart.Cid;
            }
            if (version != selection || !inFeed || CurrentPlayingFeed == null) yield break;
            resolving = false;
            pendingPartIndex = -1;
            if (resolved == null || !string.IsNullOrEmpty(resolved.Error) || !resolved.HasVideo)
            {
                SyncPartLabelsAndNotify();
                plugin?.Fail(resolved?.Error ?? "分 P 切换失败");
                RefreshPlaybackState();
                yield break;
            }
            PlaybackSessionGeneration++;
            ClearPersistedOverrideBeforePartSwitch();
            if (!manualProjectionOverride) feed.view_type = feed.catalogMedia?.Projection ?? "flat";
            BeginPart();
            if (keepPc3D) play3DClick = true;
            onlinePartIndex = targetIndex;
            feed.spatialCache = null;
            feed.requestedPart = resolved.IsPgc ? resolved.PartPage : reqPage;
            feed.bilibiliCid = resolved.Cid > 0 ? resolved.Cid : targetPart.Cid;
            SyncExternalEpisode(feed, resolved);
            ApplyResolvedDescriptor(feed, resolved, preserveExistingParts: true);
            watchedSeconds = 0d;
            resumeSeconds = requestedResume = OnlineStartSeconds(feed, resolved, fromPartEnded);
            nextSave = Time.realtimeSinceStartupAsDouble + 5d;
            nextHeartbeatAt = Time.realtimeSinceStartupAsDouble + 15d;
            if (stereoFromConvertedTrack && feed.spatialCache != null) OpenConvertedCacheDecoder(feed.spatialCache);
            else OpenDescriptorDecoder(resolved);
            SyncPartLabelsAndNotify();
        }

        void SyncExternalEpisode(Feed feed, PlaybackSourceDescriptor resolved)
        {
            if (feed?.catalogMedia == null || resolved == null) return;
            if (feed.catalogMedia.Source == RemoteMediaRules.EmbySourceId &&
                resolved.PartPage > 0 && !string.IsNullOrEmpty(resolved.EmbyServerId) && !string.IsNullOrEmpty(resolved.EmbyItemId))
            {
                string embyUri = RemoteMediaRules.BuildEmbyItemUri(resolved.EmbyServerId, resolved.EmbyItemId);
                int eIdx = activePlaylist.FindIndex(m => m.Source == RemoteMediaRules.EmbySourceId && m.Uri == embyUri);
                if (eIdx >= 0)
                {
                    activePlaylistIndex = CurrentPlayingIndex = eIdx;
                    var embyMedia = feed.catalogMedia = activePlaylist[eIdx];
                    feed.uuid = embyMedia.Key;
                    feed.title = embyMedia.Title;
                    feed.duration = embyMedia.Duration;
                    resolved.ContentKey = embyMedia.CanonicalKey;
                    topBar?.UpdateFeedInfo(feed);
                }
                else
                {
                    if (!string.IsNullOrEmpty(resolved.Title)) feed.title = resolved.Title;
                    if (resolved.DurationSeconds > 0d) feed.duration = (float)resolved.DurationSeconds;
                    topBar?.UpdateFeedInfo(feed);
                }
                return;
            }
            // Detail pages use one playlist entry per episode. Short feeds use one per series.
            if (feed.catalogMedia.Source != ExternalSourceRules.SourceId ||
                !ExternalSourceRules.TryParseItemUri(feed.catalogMedia.Uri, out var mode, out var item,
                    out var route, out int episode) || episode < 0 || resolved.PartPage <= 0) return;
            string uri = ExternalSourceRules.BuildItemUri(mode, item, route, resolved.PartPage - 1);
            int index = activePlaylist.FindIndex(m => m.Source == ExternalSourceRules.SourceId && m.Uri == uri);
            if (index < 0) return;
            activePlaylistIndex = CurrentPlayingIndex = index;
            var media = feed.catalogMedia = activePlaylist[index];
            feed.uuid = media.Key;
            feed.title = media.Title;
            feed.duration = media.Duration;
            resolved.ContentKey = media.CanonicalKey;
            topBar?.UpdateFeedInfo(feed);
        }

        IEnumerator ResolveAndSwitchPart(int version, int targetIndex, int targetFileId, bool fromPartEnded)
        {
            var catalog = PlayerApp.GetNetworkManager();
            if (!catalog || CurrentPlayingFeed == null) yield break;
            var reqFeed = new Feed
            {
                avmMovieId = CurrentPlayingFeed.avmMovieId,
                requestedPart = targetFileId
            };
            NetworkManager.AvmPlayback resolved = null;
            double? requestedStart = fromPartEnded ? 0d : (double?)null;
            yield return catalog.ResolvePlayback(reqFeed, plan => resolved = plan, startAt: requestedStart, populateSiblingParts: false);
            if (version != selection || !inFeed || CurrentPlayingFeed == null || ticket?.Parts == null ||
                targetIndex < 0 || targetIndex >= ticket.Parts.Count)
            {
                if (resolved != null) catalog.SavePlayback(resolved, resolved.ResumeSeconds, 0, 0, ended: true, finished: false);
                yield break;
            }
            resolving = false;
            pendingPartIndex = -1;
            if (resolved == null || !string.IsNullOrEmpty(resolved.Error) || resolved.CurrentPart == null ||
                resolved.CurrentFileId != targetFileId || string.IsNullOrEmpty(resolved.CurrentPart.Url) ||
                (!string.IsNullOrEmpty(ticket.VersionKey) && ticket.VersionKey != resolved.VersionKey) ||
                (!string.IsNullOrEmpty(ticket.LibraryId) && ticket.LibraryId != resolved.LibraryId))
            {
                SyncPartLabelsAndNotify();
                plugin?.Fail(resolved?.Error ?? "分段切换失败");
                RefreshPlaybackState();
                yield break;
            }
            PlaybackSessionGeneration++;
            if (resolved.Parts.Count == 1 && string.IsNullOrEmpty(resolved.VersionKey) && ticket.Parts.Count > 1)
            {
                // A legacy ticket only signs the requested part.
                ticket.Parts[targetIndex] = resolved.CurrentPart;
                ticket.StateUrl = resolved.StateUrl;
                ticket.SessionClosed = false;
                ticket.Index = targetIndex;
            }
            else ticket = resolved;
            CurrentPlayingFeed.requestedPart = targetFileId;
            CurrentPlayingFeed.avmFileId = targetFileId;
            watchedSeconds = 0d;
            resumeSeconds = requestedResume = !fromPartEnded && resolved.ResumeSeconds > 0.5 ? resolved.ResumeSeconds : 0d;
            nextSave = Time.realtimeSinceStartupAsDouble + 5d;
            ClearPersistedOverrideBeforePartSwitch();
            if (!manualProjectionOverride) CurrentPlayingFeed.view_type = CurrentPlayingFeed.catalogMedia?.Projection ?? "flat";
            bool keepPc3D = stereoFromConvertedTrack && stereo && !explicitForce2D;
            BeginPart();
            if (keepPc3D) play3DClick = true;
            ApplyResolvedAvmPart(CurrentPlayingFeed, ticket, out string urlToOpen);
            OpenAvmPartUrl(urlToOpen);
            SyncPartLabelsAndNotify();
        }

        void OnApplicationQuit() { SaveProgress(true); FlushPendingPrefs(); PerVideoSettingsStore.Instance.Flush(); }

        void OnDestroy()
        {
            StopCompatMonitor();
            FlushPendingPrefs();
            viewSubscription?.Dispose();
            if (plugin) plugin.TrackSwitchCommitted -= OnTrackCommitted;
            if (plugin) plugin.PlaybackRequested -= DecoderOpened;
            if (plugin) plugin.VideoDimensionsChanged -= OnPluginVideoDimensionsChanged;
            if (plugin) plugin.ChromaKeyChanged -= OnPluginChromaKeyChanged;
            if (plugin) plugin.RvmMattingChanged -= OnPluginRvmMattingChanged;
            if (plugin) plugin.HdrStateChanged -= OnPluginHdrStateChanged;
            if (observedCache != null) observedCache.CacheRefreshed -= InvalidateMissingCache;
            if (plugin && plugin.OnPlaybackEndedEvent != null) plugin.OnPlaybackEndedEvent.RemoveListener(OnPartEnded);
        }

        public void PlayFeed(Feed feed, int index = 0, List<Feed> feedWindow = null)
        {
            if (feed == null) return;
            SaveProgress(ended: true, finished: false, flushDisk: false);
            CancelResolution();
            PlaybackSessionGeneration++;
            bool forceRefresh = forceRefreshNextResolve;
            forceRefreshNextResolve = false;
            autoReResolveCount = 0;
            lastAutoReResolveAt = -1d;
            sustainedPlaySeconds = 0d;
            embyPlayingReported = false;
            lastEmbyTickPosMs = -1L;
            lastEmbySessionKey = "";
            bool sameMovie = inFeed && ReferenceEquals(CurrentPlayingFeed, feed);
            if (!sameMovie) BeginMovie(feed, pendingExplicitForce2D, pendingExplicit3D);
            pendingExplicit3D = false;
            onlineParts.Clear();
            onlinePartIndex = -1;
            pendingPartIndex = -1;
            pendingExplicitForce2D = false;
            PreferFlatPreviewForCurrentFeed = explicitForce2D && sourcePanorama;
            autoPanoSettleFrames = 0;
            autoPanoEvaluated = false;
            inFeed = true;
            ResetConversion(feed);
            playIntent = true;
            reachedEnd = false;
            resumeSeconds = watchedSeconds = 0;
            nextHeartbeatAt = Time.realtimeSinceStartupAsDouble + 15d;
            CurrentPlayingFeed = feed;
            observedCache = PlayerApp.GetNetworkManager()?.Catalog;
            if (observedCache != null) observedCache.CacheRefreshed += InvalidateMissingCache;
            CurrentPlayingIndex = index;
            plugin.BeginSelection(feed.uuid);
            if (!manualStereoOverride)
            {
                bool native = feed.catalogMedia?.Native ?? (Layout(feed.stereo_mode) != 0);
                ConfigureFlatStart(feed, native, native ? feed.catalogMedia?.Layout ?? feed.stereo_mode : "mono",
                    feed.spatialCache, resolved: false);
            }
            var controls = PlaybackControlsController.EnsureCreated(this, plugin, topBar);
            controls?.PrepareForMediaSwitch(requireHoldRelease: true);
            plugin.SetPlaybackSpeed(1.0f, persist: false);
            plugin.SetSeekAvailable(false);
            controls?.OnFeedSelected(
                feed,
                CurrentPerVideoMediaKey(feed, feed.sourceDescriptor),
                feed.sourceDescriptor,
                feed.catalogMedia?.LibraryId ?? "",
                feed.catalogMedia?.DeviceFilePath ?? "",
                feed.catalogMedia?.IsPcFile == true,
                feed.catalogMedia?.IsPcFile == true ? (feed.catalogMedia.Value ?? "") : "");
            resolving = true;
            isCurrentVideoReadyAndPlaying.Value = false;
            Relighted.SetCurrentVideoSupportsFloorProjection(feed.SupportsFloorProjection());
            SetStereo(feed.stereo_mode);
            plugin.SetProjection(ProjectionOf(feed));
            topBar?.UpdateFeedInfo(feed);
            PlayerApp.GetPanoModeController()?.UpdateFeedInfo(feed);
            RefreshPlaybackState();
            StartCoroutine(OpenSelected(feed, selection, forceRefresh));
            if (!feed.seekable && feed.uuid != null && feed.uuid.StartsWith("spatial:", StringComparison.Ordinal))
            {
                var catalog = PlayerApp.GetNetworkManager();
                int version = selection;
                if (catalog) StartCoroutine(catalog.WatchSpatialCache(feed, () => version == selection && inFeed, error =>
                {
                    plugin.SetSeekAvailable(feed.seekable);
                    if (error != null) plugin.Fail(error);
                    else UpdateCacheLabel();
                }));
            }
        }

        static readonly Regex Vr360Name = new(
            @"(?:(?<![a-z0-9])vr[\s_-]*360(?![a-z0-9])|(?<![a-z0-9])360(?:[\s_-]*(?:vr|3d|sbs|lr|rl|tb|ou|3dh|3dv|mono|2d|over[\s_-]?under|top[\s_-]?bottom|side[\s_-]?by[\s_-]?side)(?![a-z0-9])|x180(?![a-z0-9])|\s*(?:(?:°|度)\s*(?:全景|vr|3d|sbs|lr|rl|tb|ou)|全景))|(?<![a-z0-9])(?:sbs|lr|rl|tb|ou|3dh|3dv|mono|equirect(?:angular)?|mkx)[\s_-]*360(?![a-z0-9]))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Vr180Name = new(
            @"(?:(?<![a-z0-9])vr[\s_-]*180(?![a-z0-9])|(?<![a-z0-9])180(?:[\s_-]*(?:vr|3d|sbs|lr|rl|tb|ou|3dh|3dv|mono|2d|over[\s_-]?under|top[\s_-]?bottom|side[\s_-]?by[\s_-]?side)(?![a-z0-9])|x180(?![a-z0-9])|\s*(?:(?:°|度)\s*(?:全景|vr|3d|sbs|lr|rl|tb|ou)|全景))|(?<![a-z0-9])(?:sbs|lr|rl|tb|ou|3dh|3dv|mono|half[\s_-]*equirect|equirect(?:angular)?|mkx)[\s_-]*180(?![a-z0-9])|(?<![a-z0-9])(?:mkx200|fisheye190|halfequirect)(?![a-z0-9]))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex OverUnderName = new(
            @"(?:^|[^a-z0-9])(?:ou|tb|3dv|over[\s_-]?under|top[\s_-]?bottom)(?=$|[^a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SideBySideName = new(
            @"(?:^|[^a-z0-9])(?:sbs|lr|rl|3dh|side[\s_-]?by[\s_-]?side)(?=$|[^a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex MonoName = new(
            @"(?:^|[^a-z0-9])(?:mono|2d)(?=$|[^a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static void InferAvmFormat(Feed feed, NetworkManager.AvmPlayback plan, out string viewType, out string stereoMode, out bool isNativeStereo)
        {
            bool allowFilenameTags = AutoDetectFilenameEnabled;
            string formatName = allowFilenameTags ? (plan?.CurrentFilename ?? "") : "";
            if (allowFilenameTags && string.IsNullOrWhiteSpace(formatName)) formatName = feed?.title ?? "";
            bool isVr = (plan != null && plan.IsVr) || Panoramic(feed?.catalogMedia?.Projection);

            bool match180 = allowFilenameTags && !string.IsNullOrEmpty(formatName) && Vr180Name.IsMatch(formatName);
            bool match360 = allowFilenameTags && !string.IsNullOrEmpty(formatName) && Vr360Name.IsMatch(formatName);
            bool matchTb = allowFilenameTags && !string.IsNullOrEmpty(formatName) && (OverUnderName.IsMatch(formatName) || StereoAspect.HasLayoutTag(2, formatName));
            bool matchSbs = allowFilenameTags && !string.IsNullOrEmpty(formatName) && (SideBySideName.IsMatch(formatName) || StereoAspect.HasLayoutTag(1, formatName));
            bool matchMono = allowFilenameTags && !string.IsNullOrEmpty(formatName) && MonoName.IsMatch(formatName);
            bool explicitFlat2DPart = matchMono && !match180 && !match360 && !matchTb && !matchSbs;

            if (match360 && !match180)
                viewType = "360";
            else if (match180)
                viewType = "VR180";
            else if (explicitFlat2DPart)
                viewType = "flat";
            else
            {
                StereoAutoDetectRules.ResolveMetadataFallback(
                    feed?.catalogMedia?.Projection,
                    feed?.catalogMedia?.Layout,
                    feed?.catalogMedia?.Native == true,
                    isVr,
                    out int fbProj,
                    out _);
                viewType = ProjectionToViewType(fbProj);
            }

            if (matchTb)
                stereoMode = "tb";
            else if (matchSbs)
                stereoMode = "sbs";
            else if (matchMono)
                stereoMode = "mono";
            else
            {
                StereoAutoDetectRules.ResolveMetadataFallback(
                    viewType,
                    feed?.catalogMedia?.Layout,
                    feed?.catalogMedia?.Native == true,
                    isVr || match180 || match360,
                    out _,
                    out int fbLayout);
                stereoMode = LayoutToStereoMode(fbLayout);
            }

            isNativeStereo = Layout(stereoMode) != 0 && (isVr || match180 || match360 || matchTb || matchSbs || feed?.catalogMedia?.Native == true);
        }

        static string ProjectionToViewType(int projectionCode) =>
            projectionCode == 2 ? "360" : projectionCode == 1 ? "VR180" : "flat";

        static string LayoutToStereoMode(int stereoLayout) =>
            stereoLayout == 1 ? "sbs" : stereoLayout == 2 ? "tb" : "mono";

        bool IsPartResolutionPending => resolving || pendingPartIndex >= 0;

        string CurrentActivePerVideoMediaKey() =>
            PlaybackControlsController.Instance != null && !string.IsNullOrEmpty(PlaybackControlsController.Instance.CurrentMediaKey)
                ? PlaybackControlsController.Instance.CurrentMediaKey
                : CurrentPerVideoMediaKey(CurrentPlayingFeed);

        bool IsStereoPartIdentitySynced => StereoAutoDetectRules.IsPartIdentitySynced(
            stereoPartIdentitySynced,
            IsPartResolutionPending,
            stereoSyncedMediaKey,
            CurrentActivePerVideoMediaKey());

        bool TryResolveVerifiedOnlinePartLabel(Feed feed, PlaybackSourceDescriptor desc, out string verifiedLabel)
        {
            if (!string.IsNullOrWhiteSpace(desc?.PartLabel))
            {
                verifiedLabel = desc.PartLabel.Trim();
                return true;
            }
            if (!string.IsNullOrWhiteSpace(originalDescriptor?.PartLabel))
            {
                verifiedLabel = originalDescriptor.PartLabel.Trim();
                return true;
            }

            IReadOnlyList<PlaybackPartInfo> sourceParts = (desc?.Parts != null && desc.Parts.Count > 0)
                ? desc.Parts
                : ((originalDescriptor?.Parts != null && originalDescriptor.Parts.Count > 0)
                    ? originalDescriptor.Parts
                    : (onlineParts.Count > 0 ? onlineParts : null));
            if (sourceParts == null || sourceParts.Count == 0)
            {
                verifiedLabel = null;
                return false;
            }

            long activeCid = desc != null && desc.Cid > 0 ? desc.Cid
                : (originalDescriptor != null && originalDescriptor.Cid > 0 ? originalDescriptor.Cid
                : (feed != null ? feed.bilibiliCid : 0L));
            int activePage = desc != null && desc.PartPage > 0 ? desc.PartPage
                : (originalDescriptor != null && originalDescriptor.PartPage > 0 ? originalDescriptor.PartPage
                : (feed != null ? feed.requestedPart : 0));

            var identities = new StereoAutoDetectRules.OnlinePartIdentity[sourceParts.Count];
            for (int i = 0; i < sourceParts.Count; i++)
            {
                var p = sourceParts[i];
                identities[i] = p != null
                    ? new StereoAutoDetectRules.OnlinePartIdentity(p.Cid, p.Page, p.Label)
                    : default;
            }
            return StereoAutoDetectRules.TryFindVerifiedPartLabel(identities, activeCid, activePage, out verifiedLabel);
        }

        string ResolveAutoDetectFilename(Feed feed, NetworkManager.AvmPlayback plan = null, PlaybackSourceDescriptor desc = null)
        {
            bool isMultiPart =
                (plan?.Parts?.Count ?? 0) > 1 ||
                (desc?.Parts?.Count ?? 0) > 1 ||
                (originalDescriptor?.Parts?.Count ?? 0) > 1 ||
                PartCount > 1;
            string partFilename = !string.IsNullOrWhiteSpace(plan?.CurrentFilename)
                ? plan.CurrentFilename
                : ticket?.CurrentFilename;
            TryResolveVerifiedOnlinePartLabel(feed, desc, out string partLabel);
            string descTitle = !string.IsNullOrWhiteSpace(desc?.Title)
                ? desc.Title
                : originalDescriptor?.Title;
            string mediaUrl = !string.IsNullOrWhiteSpace(desc?.PrimaryVideoUrl)
                ? desc.PrimaryVideoUrl
                : (!string.IsNullOrWhiteSpace(originalUrl) ? originalUrl : feed?.video_url);

            return StereoAutoDetectRules.ResolveAutoDetectCandidateName(
                isMultiPart,
                partFilename,
                partLabel,
                feed?.catalogMedia?.DeviceFilePath,
                descTitle,
                feed?.title,
                mediaUrl);
        }

        bool TryGetSavedStereoOverride(string mediaKey, string filename, int width, int height, out StereoAutoDetectResult savedResult)
        {
            savedResult = null;
            if (string.IsNullOrEmpty(mediaKey)) return false;
            if (!PerVideoSettingsStore.Instance.TryGetVideo(mediaKey, out PerVideoSettingsRecord rec, touchLru: false))
                return false;
            return StereoAutoDetectRules.TryResolveSavedOverride(
                rec.StereoModeOverride,
                rec.StereoEyesSwapped,
                filename,
                width,
                height,
                CurrentAutoDetectOptions,
                out savedResult);
        }

        internal void PersistCurrentManualStereoOverride()
        {
            if (!plugin || !inFeed || CurrentPlayingFeed == null) return;
            if (!StereoAutoDetectRules.CanPersistManualStereoOverride(stereoFromConvertedTrack, !IsStereoPartIdentitySynced)) return;
            string mediaKey = PlaybackControlsController.Instance != null && !string.IsNullOrEmpty(PlaybackControlsController.Instance.CurrentMediaKey)
                ? PlaybackControlsController.Instance.CurrentMediaKey
                : CurrentPerVideoMediaKey(CurrentPlayingFeed);
            int curLayout = plugin.StereoLayout;
            bool curSwapped = curLayout != 0 && plugin.StereoEyesSwapped;
            DetectedStereoFormat fmt = StereoAutoDetectRules.ComposeFormat((int)plugin.Projection, curLayout, (int)PackingOverride);
            lastStereoDetectResult = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
            {
                HasManualOverride = true,
                ManualFormat = fmt,
                ManualPackingCode = (int)PackingOverride,
                ManualEyesSwapped = curSwapped
            }, CurrentAutoDetectOptions);
            if (!string.IsNullOrEmpty(mediaKey))
            {
                int code = (int)fmt;
                bool? swapStore = curLayout != 0 ? (bool?)curSwapped : null;
                PerVideoSettingsStore.Instance.UpdateVideo(mediaKey, rec =>
                {
                    rec.StereoModeOverride = code;
                    rec.StereoEyesSwapped = swapStore;
                }, flushImmediately: false);
            }
        }

        ResolvedStereoPartFormat ResolveCurrentPartFormat(
            string mediaKey,
            string filename,
            int videoWidth,
            int videoHeight,
            int defaultProjection,
            int defaultLayout,
            out bool appliedOverrideOrAuto)
        {
            appliedOverrideOrAuto = false;

            // Priority 0: Per-video saved manual override for THIS part (never clobbers Session Manual).
            if (!explicitForce2D && TryGetSavedStereoOverride(mediaKey, filename, videoWidth, videoHeight, out StereoAutoDetectResult savedRes))
            {
                stereoOverrideState.ApplyPersistedOverride(savedRes);
                lastStereoDetectResult = savedRes;
                appliedOverrideOrAuto = true;
            }
            else
            {
                // Run part-scoped auto-detect into Layer 3 (independent of Layer 1 Session Manual).
                var detected = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
                {
                    Filename = filename ?? "",
                    VideoWidth = videoWidth,
                    VideoHeight = videoHeight
                }, CurrentAutoDetectOptions);
                lastStereoDetectResult = detected;
                if (detected.SignalSource != StereoDetectSignalSource.Default)
                {
                    stereoOverrideState.ApplyAutoDetect(detected);
                    appliedOverrideOrAuto = true;
                }
            }

            if (stereoOverrideState.HasSessionProjection || stereoOverrideState.HasSessionLayout ||
                stereoOverrideState.HasSessionPacking || stereoOverrideState.SessionEyesSwapped.HasValue)
                appliedOverrideOrAuto = true;

            return stereoOverrideState.ResolveEffective(
                defaultProjection,
                defaultLayout,
                StereoPacking.Auto,
                defaultEyesSwapped: false,
                defaultPreferFlat: explicitForce2D && defaultProjection != 0);
        }

        void ApplyAutoDetectOverrideToRuntime(Feed feed, StereoAutoDetectResult result, bool isManualOverride, bool syncPanoShell)
        {
            if (feed == null || result == null || !plugin) return;
            lastStereoDetectResult = result;
            string viewType = ProjectionToViewType(result.ProjectionCode);
            string stereoMode = LayoutToStereoMode(result.StereoLayout);

            if (isManualOverride)
            {
                manualFormat = result.StereoLayout == 0 ? ManualFormat.Mono
                    : result.StereoLayout == 2 ? ManualFormat.Ou : ManualFormat.Sbs;
                sourcePanorama = result.IsVr;
                if (!result.IsVr) PreferFlatPreviewForCurrentFeed = true;
            }
            else
            {
                sourcePanorama = result.IsVr;
                currentPartNative = result.IsStereo;
                currentPartMonoOverride = !result.IsStereo;
                if (result.IsStereo) nativeStereoLayout = result.StereoLayout == 2 ? 2 : 1;
            }

            feed.view_type = viewType;
            if (result.IsStereo || result.IsVr)
            {
                ClearLocalConversion();
                depthPending = false;
                if (IsOnDevice3DActive) plugin.ForceAbortOnDevice3D();
            }

            if (syncPanoShell)
            {
                stereo = feed.startStereo = result.IsStereo;
                feed.stereo_mode = stereoMode;
                var proj = ProjectionOf(feed);
                Relighted.SetCurrentVideoSupportsFloorProjection(proj == MyVulkanSurfacePlugin.VideoProjection.Flat);
                plugin.SetProjection(proj);
                plugin.SetNativeEyeFlatten(0f);
                plugin.SetStereoEyeSwap(result.IsStereo && result.EyesSwapped);
                plugin.SetStereoLayout(result.StereoLayout);
                plugin.RefreshDisplayAspect();
                var pano = PlayerApp.GetPanoModeController();
                pano?.SyncProjectionUI(proj);
                if (proj == MyVulkanSurfacePlugin.VideoProjection.Flat)
                    pano?.TryExitPanoMode();
                else if (!PreferFlatPreviewForCurrentFeed && pano && !plugin.IsPanoMode.Value)
                    pano.EnterPanoMode();
                plugin.NotifyFormatChanged();
            }
            else
            {
                plugin.SetStereoEyeSwap(result.IsStereo && result.EyesSwapped);
            }
        }

        void OnPluginChromaKeyChanged()
        {
            if (!plugin || !inFeed) return;
            if (plugin.IsChromaKeyActive || plugin.IsRvmMattingBusyOrActive || plugin.IsDv5Active)
            {
                // Silently cancel any pending 3D warmup without poisoning depthFailed or showing a failure toast.
                depthPending = false;
                return;
            }
            if (OrdinaryFlat && !IsOnDevice3DActive && !depthFailed)
            {
                attemptedGeneration = -1;
                stableAfter = double.PositiveInfinity;
            }
        }

        void OnPluginRvmMattingChanged()
        {
            OnPluginChromaKeyChanged();
        }

        void OnPluginHdrStateChanged()
        {
            OnPluginChromaKeyChanged();
        }

        void OnPluginVideoDimensionsChanged(int width, int height)
        {
            if (aspectAutoDetectEvaluatedForCurrentDecoder || !IsStereoPartIdentitySynced || !inFeed || CurrentPlayingFeed == null || !plugin ||
                stereoOverrideState.HasPersistedOverride || stereoFromConvertedTrack || explicitForce2D)
                return;
            aspectAutoDetectEvaluatedForCurrentDecoder = true;

            string mediaKey = PlaybackControlsController.Instance != null && !string.IsNullOrEmpty(PlaybackControlsController.Instance.CurrentMediaKey)
                ? PlaybackControlsController.Instance.CurrentMediaKey
                : CurrentPerVideoMediaKey(CurrentPlayingFeed);
            string filename = ResolveAutoDetectFilename(CurrentPlayingFeed);
            if (TryGetSavedStereoOverride(mediaKey, filename, width, height, out _)) return;

            var detected = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
            {
                Filename = filename,
                VideoWidth = width,
                VideoHeight = height
            }, CurrentAutoDetectOptions);

            if (detected.SignalSource == StereoDetectSignalSource.Default)
                return;

            stereoOverrideState.ApplyAutoDetect(detected);
            var eff = stereoOverrideState.ResolveEffective((int)plugin.Projection, plugin.StereoLayout);

            var effFmt = StereoAutoDetectRules.ComposeFormat(eff.ProjectionCode, eff.StereoLayout, (int)eff.Packing);
            StereoAutoDetectRules.DecomposeFormat(effFmt, out int p, out int l, out int pk, out string pName, out string sName);
            var effResult = new StereoAutoDetectResult
            {
                Format = effFmt,
                ProjectionCode = p,
                StereoLayout = l,
                PackingCode = pk,
                ProjectionName = pName,
                StereoModeName = sName,
                EyesSwapped = eff.EyesSwapped,
                SignalSource = eff.Source,
                Confidence = detected.Confidence,
                Reason = detected.Reason
            };
            lastStereoDetectResult = effResult;

            bool changed =
                eff.ProjectionCode != (int)plugin.Projection ||
                eff.StereoLayout != plugin.StereoLayout ||
                eff.EyesSwapped != plugin.StereoEyesSwapped;
            if (changed)
            {
                ApplyAutoDetectOverrideToRuntime(CurrentPlayingFeed, effResult, isManualOverride: false, syncPanoShell: true);
            }
            else
            {
                plugin.RefreshDisplayAspect();
                plugin.NotifyFormatChanged();
            }
        }

        public bool RedetectStereoFormat(out string feedback)
        {
            feedback = "";
            if (!plugin || !inFeed || CurrentPlayingFeed == null)
                return false;

            if (!StereoAutoDetectRules.CanRedetectStereoFormat(stereoFromConvertedTrack, !IsStereoPartIdentitySynced, out string blockedReason))
            {
                feedback = blockedReason;
                return false;
            }

            string mediaKey = PlaybackControlsController.Instance != null && !string.IsNullOrEmpty(PlaybackControlsController.Instance.CurrentMediaKey)
                ? PlaybackControlsController.Instance.CurrentMediaKey
                : CurrentPerVideoMediaKey(CurrentPlayingFeed);
            if (!string.IsNullOrEmpty(mediaKey))
            {
                PerVideoSettingsStore.Instance.UpdateVideo(mediaKey, rec =>
                {
                    rec.StereoModeOverride = null;
                    rec.StereoEyesSwapped = null;
                }, flushImmediately: false);
            }

            stereoOverrideState.ClearAllForRedetect();
            manualFormat = ManualFormat.Auto;
            PreferFlatPreviewForCurrentFeed = false;
            aspectAutoDetectEvaluatedForCurrentDecoder = plugin.ActiveVideoWidth > 0 && plugin.ActiveVideoHeight > 0;

            string filename = ResolveAutoDetectFilename(CurrentPlayingFeed);
            var detected = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
            {
                Filename = filename,
                VideoWidth = plugin.ActiveVideoWidth,
                VideoHeight = plugin.ActiveVideoHeight
            }, CurrentAutoDetectOptions);

            if (detected.SignalSource != StereoDetectSignalSource.Default)
            {
                stereoOverrideState.ApplyAutoDetect(detected);
            }
            else
            {
                int fbProj, fbLayout;
                if (hasPartMetadataDefaults)
                {
                    fbProj = partMetadataDefaultProj;
                    fbLayout = partMetadataDefaultLayout;
                }
                else if (ticket != null)
                {
                    string fbView = CurrentPlayingFeed.catalogMedia?.Projection ?? "flat";
                    string fbStereo = CurrentPlayingFeed.catalogMedia?.Native == true ? (CurrentPlayingFeed.catalogMedia.Layout ?? "sbs") : "mono";
                    bool isVrHint = ticket.IsVr || Panoramic(fbView);
                    StereoAutoDetectRules.ResolveMetadataFallback(
                        fbView, fbStereo, CurrentPlayingFeed.catalogMedia?.Native == true, isVrHint,
                        out fbProj, out fbLayout);
                }
                else
                {
                    StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                        originalDescriptor?.ViewType,
                        CurrentPlayingFeed.view_type,
                        CurrentPlayingFeed.catalogMedia?.Projection,
                        originalDescriptor?.StereoMode,
                        CurrentPlayingFeed.catalogMedia?.Native == true,
                        CurrentPlayingFeed.catalogMedia?.Layout,
                        out fbProj,
                        out fbLayout);
                }
                if (fbProj != 0 || fbLayout != 0)
                {
                    var fbFmt = StereoAutoDetectRules.ComposeFormat(fbProj, fbLayout, 0);
                    StereoAutoDetectRules.DecomposeFormat(fbFmt, out int p, out int l, out int pk, out string pName, out string sName);
                    detected = new StereoAutoDetectResult
                    {
                        Format = fbFmt,
                        ProjectionCode = p,
                        StereoLayout = l,
                        PackingCode = pk,
                        ProjectionName = pName,
                        StereoModeName = sName,
                        SignalSource = StereoDetectSignalSource.Default,
                        Confidence = 0.5f,
                        Reason = "metadata_fallback"
                    };
                }
            }

            ApplyAutoDetectOverrideToRuntime(CurrentPlayingFeed, detected, isManualOverride: false, syncPanoShell: true);
            string fmtLabel = StereoAutoDetectRules.FormatDisplayLabel(detected.Format);
            string srcLabel = StereoAutoDetectRules.SignalSourceLabel(detected.SignalSource);
            feedback = $"已重新识别：{fmtLabel}（{srcLabel}）";
            return true;
        }

        void ApplyResolvedAvmPart(Feed feed, NetworkManager.AvmPlayback plan, out string urlToOpen)
        {
            var part = plan?.CurrentPart;
            int fileId = part?.Id ?? 0;
            string partUrl = part?.Url ?? "";
            InferAvmFormat(feed, plan, out string viewType, out string inferredStereo, out bool isNativeStereo);

            int defaultProj = viewType.IndexOf("360", StringComparison.OrdinalIgnoreCase) >= 0 ? 2
                : (Panoramic(viewType) ? 1 : 0);
            int defaultLayout = Layout(inferredStereo);
            if (!hasPartMetadataDefaults)
            {
                // Snapshot strictly from pure catalog/plan metadata (never filename inference from InferAvmFormat)
                // so disabling filename auto-detect and clicking Redetect can cleanly revert to pure metadata.
                string pureAvmView = feed.catalogMedia?.Projection ?? "";
                if (string.IsNullOrWhiteSpace(pureAvmView) && plan?.IsVr == true)
                    pureAvmView = "VR180";
                bool pureAvmNative = feed.catalogMedia?.Native == true;
                string pureAvmStereo = pureAvmNative
                    ? (StereoAutoDetectRules.ParseStereoLayoutName(feed.catalogMedia?.Layout) != 0 ? feed.catalogMedia.Layout : "sbs")
                    : "mono";
                StereoAutoDetectRules.ResolveMetadataFallback(
                    pureAvmView,
                    pureAvmStereo,
                    pureAvmNative,
                    (plan?.IsVr == true) || Panoramic(pureAvmView),
                    out partMetadataDefaultProj,
                    out partMetadataDefaultLayout);
                hasPartMetadataDefaults = true;
            }

            string avmMediaKey = CurrentPerVideoMediaKey(feed, null, plan?.LibraryId, fileId);
            string avmFilename = ResolveAutoDetectFilename(feed, plan, null);
            var eff = ResolveCurrentPartFormat(
                avmMediaKey, avmFilename,
                plugin ? plugin.ActiveVideoWidth : 0,
                plugin ? plugin.ActiveVideoHeight : 0,
                defaultProj,
                defaultLayout,
                out bool appliedOverrideOrAuto);

            if (appliedOverrideOrAuto)
            {
                viewType = ProjectionToViewType(eff.ProjectionCode);
                inferredStereo = LayoutToStereoMode(eff.StereoLayout);
                isNativeStereo = eff.IsStereo;
                manualFormat = eff.ManualFormat;
                sourcePanorama = eff.IsVr;
                feed.view_type = viewType;
                PreferFlatPreviewForCurrentFeed = eff.PreferFlatPreview;
                plugin?.SetStereoEyeSwap(eff.IsStereo && eff.EyesSwapped);
            }
            else
            {
                plugin?.SetStereoEyeSwap(false);
                sourcePanorama = Panoramic(viewType);
                PreferFlatPreviewForCurrentFeed = eff.PreferFlatPreview;
            }
            // The drawer's explicit 2D correction is for mislabeled AVM files.
            // Keep the panorama exclusion even when the user corrects the projection.
            if (sourcePanorama && explicitForce2D)
            {
                stereoOverrideState.SetSessionProjection(0, preferFlat: true);
                stereoOverrideState.SetSessionLayout(0, ManualFormat.Mono, eyesSwapped: false);
                manualFormat = ManualFormat.Mono;
                PreferFlatPreviewForCurrentFeed = true;
                feed.view_type = "flat";
                isNativeStereo = false;
                inferredStereo = "mono";
            }
            if (!manualProjectionOverride) feed.view_type = viewType;
            stereoPartIdentitySynced = true;
            stereoSyncedMediaKey = avmMediaKey ?? "";
            var repo = PlayerApp.GetNetworkManager()?.Catalog;
            SpatialCacheItem partCache = null;
            if (feed.catalogMedia != null) feed.catalogMedia.LibraryId = plan.LibraryId;
            if (!isNativeStereo && repo != null && feed.catalogMedia != null)
                partCache = repo.FindForPart(feed.catalogMedia, fileId, plan.Index, plan.Parts.Count);
            var explicitCache = feed.spatialCache != null && repo != null && !string.IsNullOrEmpty(feed.spatialCache.Id)
                ? (repo.FindJob(feed.spatialCache.Id) ?? feed.spatialCache)
                : feed.spatialCache;
            if (explicitCache?.Media?.FileId == fileId && explicitCache.Media.MovieId == feed.avmMovieId &&
                (explicitCache.Full || (play3DClick && explicitCache.Realtime)) && InLibrary(explicitCache, plan)) partCache = explicitCache;
            if (!InLibrary(partCache, plan)) partCache = null;
            feed.spatialCache = partCache;
            feed.avmFileId = fileId;
            if (part != null && part.DurationSeconds > 0d)
                feed.duration = (float)part.DurationSeconds;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            if (fileId > 0 && part != null && part.IsHdr)
                partUrl = PicoPcVideo.OriginalUrl(PlayerApp.GetNetworkManager()?.avmOrigin, partUrl,
                    part.Filename, part.IsHdr, part.CompatMode, part.CompatReason) ?? partUrl;
#endif
            originalUrl = partUrl;
            originalDescriptor = BuildAvmDescriptor(feed, plan, partUrl);
            PlaybackControlsController.Instance?.RefreshResolvedMediaMetadata(
                feed,
                CurrentPerVideoMediaKey(feed, originalDescriptor, plan?.LibraryId, fileId),
                originalDescriptor,
                plan?.LibraryId ?? "",
                plan?.CurrentFilename ?? "",
                feed.catalogMedia?.IsPcFile == true,
                !string.IsNullOrEmpty(plan?.FolderId) ? plan.FolderId : (feed.catalogMedia?.IsPcFile == true ? (feed.catalogMedia.Value ?? "") : ""));

            ConfigureFlatStart(feed, isNativeStereo, inferredStereo, partCache);
            urlToOpen = stereoFromConvertedTrack ? partCache.PlaybackHls : partUrl;
            feed.seekable = true;
            var projection = ProjectionOf(feed);
            Relighted.SetCurrentVideoSupportsFloorProjection(projection == MyVulkanSurfacePlugin.VideoProjection.Flat);
            plugin?.SetProjection(projection);
            PlayerApp.GetPanoModeController()?.SyncProjectionUI(projection);
        }

        PlaybackSourceDescriptor BuildAvmDescriptor(Feed feed, NetworkManager.AvmPlayback plan, string partUrl)
        {
            if (string.IsNullOrEmpty(partUrl)) return null;
            var network = PlayerApp.GetNetworkManager();
            var headers = network ? network.Connections.MediaHeaders(network.avmOrigin, partUrl) : null;
            var part = plan?.CurrentPart;
            int fileId = plan?.CurrentFileId ?? 0;
            bool hdrCompat = part?.IsHdr == true && part.CompatMode == "transcode_hdr";
            bool hdrOriginal = hdrCompat && partUrl != part.Url;
            bool isCompatHls = !hdrOriginal && ((!string.IsNullOrWhiteSpace(part?.CompatMode) &&
                !string.Equals(part.CompatMode, "direct", StringComparison.OrdinalIgnoreCase)) ||
                partUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
            string mimeType = hdrOriginal ? "" : !string.IsNullOrWhiteSpace(part?.MimeType)
                ? part.MimeType
                : (isCompatHls ? "application/vnd.apple.mpegurl" : "");
            var desc = PlaybackSourceDescriptor.FromSingleUrl(
                contentKey: CatalogMedia.AvmPartUri(feed.avmMovieId, fileId),
                source: "local",
                url: partUrl,
                headers: headers,
                seekable: true,
                bypassCache: isCompatHls || hdrOriginal,
                cacheKey: "",
                strictOriginHeaders: true,
                mimeType: mimeType);
            if (desc.VideoTrack != null && part != null && part.BitrateBps > 0)
                desc.VideoTrack.Bandwidth = part.BitrateBps;
            desc.AvmMovieId = feed.avmMovieId;
            desc.AvmFileId = fileId;
            if (hdrCompat) desc.PcHdr = hdrOriginal ? PcHdrRoute.Original : PcHdrRoute.Compatibility;
            desc.Title = feed.title ?? "";
            desc.AllowPcRtx3D = true;
            return desc;
        }

        void OpenConvertedCacheDecoder(SpatialCacheItem item)
        {
            if (item == null) return;
            StopCompatMonitor();
            if (!item.Full && observedCache?.Spatial != null)
                StartCoroutine(observedCache.Spatial.Focus(item));
            OpenDecoder(item.PlaybackHls);
            realtimeTrack = item.Realtime ? plugin.CurrentTrackId : null;
            ApplyPartialOrFullSeekLimit(item);
            if (stereo && !item.Full) monitor = StartCoroutine(WatchFull(item, selection));
        }

        public static float ComputeCompatSeekCap(double readySeconds, double totalSeconds, bool complete)
        {
            if (complete) return 1f;
            if (totalSeconds <= 0.5d) return 0f;
            double safeEnd = Math.Max(0d, readySeconds - 2.0d);
            return Mathf.Clamp((float)(safeEnd / totalSeconds), 0f, 0.99f);
        }

        void StopCompatMonitor()
        {
            if (compatMonitor != null) { StopCoroutine(compatMonitor); compatMonitor = null; }
            pendingCompatResumeSeconds = 0d;
            activeCompatProgressive = false;
        }

        bool IsActiveCompatProgressivePart(NetworkManager.AvmPlayback.Part part) =>
            !stereoFromConvertedTrack && part != null && !string.IsNullOrEmpty(part.CompatStatusUrl) && !part.CompatReady;

        internal bool EnsureCompatMonitorAfter2DCommit()
        {
            var part = ticket?.CurrentPart;
            if (!IsActiveCompatProgressivePart(part) || originalDescriptor == null || !originalDescriptor.HasVideo ||
                !string.Equals(part.Url, originalDescriptor.PrimaryVideoUrl, StringComparison.Ordinal))
                return false;
            StopCompatMonitor();
            activeCompatProgressive = true;
            if (part.DurationSeconds > 0d && CurrentPlayingFeed != null)
                CurrentPlayingFeed.duration = (float)Math.Max(CurrentPlayingFeed.duration, part.DurationSeconds);
            plugin?.SetSeekLimit(true, ComputeCompatSeekCap(
                plugin != null ? plugin.NativeReportedDurationMs / 1000d : 0d,
                CurrentPlayingFeed != null ? CurrentPlayingFeed.duration : part.DurationSeconds,
                complete: false));
            compatMonitor = StartCoroutine(WatchCompatProgress(part, selection));
            return true;
        }

        void OpenOriginalDescriptorWithCompat()
        {
            StopCompatMonitor();
            var part = ticket?.CurrentPart;
            bool progressiveCompat = IsActiveCompatProgressivePart(part) &&
                originalDescriptor != null && originalDescriptor.HasVideo &&
                string.Equals(part.Url, originalDescriptor.PrimaryVideoUrl, StringComparison.Ordinal);
            if (!progressiveCompat)
            {
                OpenDescriptorDecoder(originalDescriptor);
                return;
            }
            // Hold resume outside OpenDescriptorDecoder so an ungenerated progressive HLS range
            // never triggers the 12s black-screen resume failure timeout.
            double deferredResume = resumeSeconds > 0.5d ? resumeSeconds : 0d;
            resumeSeconds = 0d;
            OpenDescriptorDecoder(originalDescriptor);
            activeCompatProgressive = true;
            pendingCompatResumeSeconds = deferredResume;
            plugin.SetSeekLimit(true, 0f);
            compatMonitor = StartCoroutine(WatchCompatProgress(part, selection));
        }

        IEnumerator WatchCompatProgress(NetworkManager.AvmPlayback.Part part, int stamp)
        {
            var net = PlayerApp.GetNetworkManager();
            if (!net || part == null || string.IsNullOrEmpty(part.CompatStatusUrl))
            {
                if (stamp == selection) { compatMonitor = null; activeCompatProgressive = false; }
                yield break;
            }
            // Single-headset UX: strictly enforce the 4s resume grace deadline BEFORE any auto-jump,
            // wait for both server segments and Media3's local timeline to cover the target, and only
            // unlock normalized full-range seek once Media3 has caught up to the full duration.
            double resumeGraceUntil = pendingCompatResumeSeconds > 0.5d ? Time.realtimeSinceStartupAsDouble + 4.0d : -1d;
            int startManualSeeks = plugin ? plugin.ManualSeekCount : 0;
            bool notifiedFallbackFromStart = false;
            double lastResumeSeekAt = -1d;
            bool serverComplete = false;
            double lastReadySec = 0d;
            double lastTotalSec = part.DurationSeconds;
            while (stamp == selection && inFeed && activeCompatProgressive && !stereoFromConvertedTrack &&
                   plugin && plugin.PlaybackError == null)
            {
                JObject json = null;
                bool ok = false;
                if (!serverComplete)
                {
                    yield return net.ReadAvmCompatStatus(part.CompatStatusUrl, (j, success) => { json = j; ok = success; });
                    if (stamp != selection || !inFeed || !activeCompatProgressive || stereoFromConvertedTrack ||
                        !plugin || plugin.PlaybackError != null)
                        yield break;
                }

                double now = Time.realtimeSinceStartupAsDouble;
                double playerDurSec = plugin.NativeReportedDurationMs / 1000d;

                // Evaluate grace deadline and manual user interaction first so a slow HTTP response
                // or paused playback at 00:00 can never trigger a late jump after the 4s window.
                if (pendingCompatResumeSeconds > 0.5d)
                {
                    long targetMs = (long)Math.Round(pendingCompatResumeSeconds * 1000d);
                    if (lastResumeSeekAt > 0d && plugin.HasFrame && Math.Abs(plugin.PositionMs - targetMs) <= 2500L)
                    {
                        pendingCompatResumeSeconds = 0d;
                    }
                    else if (plugin.ManualSeekCount != startManualSeeks || (lastResumeSeekAt < 0d && plugin.PositionMs >= 8000L))
                    {
                        pendingCompatResumeSeconds = 0d;
                    }
                    else if (resumeGraceUntil > 0d && now >= resumeGraceUntil)
                    {
                        pendingCompatResumeSeconds = 0d;
                        if (lastResumeSeekAt < 0d && !notifiedFallbackFromStart)
                        {
                            notifiedFallbackFromStart = true;
                            topBar?.ShowFeedback("兼容流后台生成中，暂从头播放，生成到达后可拖动", 3.2f);
                        }
                    }
                }

                if (ok && json != null)
                {
                    serverComplete = CatalogMedia.Flag(json["complete"]);
                    lastReadySec = Math.Max(lastReadySec, (double?)json["ready_seconds"] ?? 0d);
                    lastTotalSec = Math.Max(lastTotalSec, (double?)json["total_seconds"] ?? 0d);
                    if (lastTotalSec > 0.5d && CurrentPlayingFeed != null)
                        CurrentPlayingFeed.duration = (float)Math.Max(CurrentPlayingFeed.duration, lastTotalSec);
                }

                if (serverComplete || (ok && json != null))
                {
                    // Attempt deferred resume only inside the grace window once BOTH server and local
                    // player timeline cover the target position (prevents ExoPlayer clamping to 3.75s).
                    if (pendingCompatResumeSeconds > 0.5d && plugin.HasFrame)
                    {
                        double targetSec = pendingCompatResumeSeconds;
                        bool serverCovers = serverComplete || lastReadySec >= targetSec + 1.5d;
                        bool playerCovers = playerDurSec >= targetSec + 0.5d ||
                            (serverComplete && lastTotalSec > 0.5d && playerDurSec >= lastTotalSec - 2.0d);
                        if (serverCovers && playerCovers && (lastResumeSeekAt < 0d || now - lastResumeSeekAt >= 0.8d))
                        {
                            lastResumeSeekAt = now;
                            plugin.SeekToPositionMs((long)Math.Round(targetSec * 1000d));
                        }
                    }

                    // Only unlock normalized full-range seek once Media3's local HLS timeline confirms
                    // the full duration; never prematurely unlock on a wall-clock timeout while short.
                    bool localTimelineFull = lastTotalSec <= 1.0d || playerDurSec >= lastTotalSec - 5.0d;
                    if (serverComplete && pendingCompatResumeSeconds <= 0.5d && localTimelineFull)
                    {
                        part.CompatReady = true;
                        activeCompatProgressive = false;
                        plugin.SetSeekAvailable(true);
                        break;
                    }

                    double effectiveReady = playerDurSec > 0.5d ? Math.Min(lastReadySec, playerDurSec) : lastReadySec;
                    plugin.SetSeekLimit(true, ComputeCompatSeekCap(effectiveReady, lastTotalSec, complete: false));
                }
                yield return new WaitForSecondsRealtime(pendingCompatResumeSeconds > 0.5d ? 0.35f : (serverComplete ? 0.5f : 1.0f));
            }
            if (stamp == selection) compatMonitor = null;
        }

        void OpenAvmPartUrl(string urlToOpen)
        {
            if (stereoFromConvertedTrack && CurrentPlayingFeed?.spatialCache != null)
            {
                OpenConvertedCacheDecoder(CurrentPlayingFeed.spatialCache);
                return;
            }
            if (!stereoFromConvertedTrack && originalDescriptor != null && originalDescriptor.HasVideo &&
                string.Equals(urlToOpen, originalDescriptor.PrimaryVideoUrl, StringComparison.Ordinal))
            {
                OpenOriginalDescriptorWithCompat();
            }
            else
            {
                StopCompatMonitor();
                OpenDecoder(urlToOpen);
            }
        }

        double OnlineStartSeconds(Feed feed, PlaybackSourceDescriptor descriptor, bool fromPartEnded = false)
        {
            if (descriptor?.Source == RemoteMediaRules.EmbySourceId)
            {
                double embyStart = !fromPartEnded && descriptor.StartPositionMs > 500L ? descriptor.StartPositionMs / 1000d : 0d;
                return RemoteMediaRules.SanitizeResumeSeconds(embyStart, descriptor.DurationSeconds);
            }
            double saved = LoadSavedResumeSeconds(feed, descriptor);
            double start = saved > 0.5 ? saved : !fromPartEnded && descriptor.StartPositionMs > 500L
                ? descriptor.StartPositionMs / 1000d : 0d;
            if (descriptor?.Source == RemoteMediaRules.CloudDriveSourceId ||
                descriptor?.Source == DeviceFolderRules.SourceId ||
                descriptor?.Source == SmbRules.SourceId)
                return RemoteMediaRules.SanitizeResumeSeconds(start, descriptor.DurationSeconds);
            if (descriptor.Source == ExternalSourceRules.SourceId && descriptor.Parts.Count > 1)
                return ExternalSourceRules.EpisodeResumeSeconds(start, descriptor.DurationSeconds);
            return start;
        }

        double LoadSavedResumeSeconds(Feed feed, PlaybackSourceDescriptor descriptor)
        {
            if (feed == null || !feed.seekable) return 0d;
            string primaryKey = ResumeKey(CurrentResumeIdentity(feed, descriptor));
            if (recentPositions.TryGetValue(primaryKey, out double recent)) return recent;
            bool persist = PlayerApp.GetNetworkManager()?.Connections.IsPreview == false;
            if (persist)
            {
                float saved = PlayerPrefs.GetFloat(primaryKey, 0f);
                if (saved > 0f) return saved;
                // External sources never had legacy saves. In a short feed the bare UUID
                // is the first episode's key, even while playing a later episode.
                if (feed.isExternalLaunch ||
                    feed.catalogMedia?.Source == ExternalSourceRules.SourceId ||
                    feed.catalogMedia?.Source == DeviceFolderRules.SourceId ||
                    feed.catalogMedia?.Source == SmbRules.SourceId ||
                    RemoteMediaRules.IsRemoteMediaSource(feed.catalogMedia?.Source)) return 0d;
                // Legacy fallback key for seamless upgrade of pre-Wave-2 saved positions.
                string legacyKey = ResumeKey(feed.uuid ?? "");
                if (!string.Equals(legacyKey, primaryKey, StringComparison.Ordinal))
                {
                    if (recentPositions.TryGetValue(legacyKey, out double legacyRecent)) return legacyRecent;
                    float legacySaved = PlayerPrefs.GetFloat(legacyKey, 0f);
                    if (legacySaved > 0f) return legacySaved;
                }
            }
            return 0d;
        }

        void ApplyResolvedDescriptor(Feed feed, PlaybackSourceDescriptor desc, bool preserveExistingParts = false)
        {
            originalDescriptor = desc;
            originalDescriptorResolvedAt = Time.realtimeSinceStartupAsDouble;
            lastAppliedQualityKey = plugin?.CurrentQualityKey ?? "auto";
            feed.sourceDescriptor = desc;
            originalUrl = desc.PrimaryVideoUrl;
            feed.video_url = originalUrl;
            feed.bilibiliAid = desc.Aid;
            feed.bilibiliCid = desc.Cid;
            feed.seekable = desc.Seekable;
            if (desc.DurationSeconds > 0) feed.duration = (float)desc.DurationSeconds;
            if (!string.IsNullOrEmpty(desc.Title) && string.IsNullOrEmpty(feed.title)) feed.title = desc.Title;
            bool creatorMetaUpdated = false;
            if (feed.catalogMedia != null)
            {
                if (desc.AuthorMid > 0 && feed.catalogMedia.AuthorMid <= 0)
                {
                    feed.catalogMedia.AuthorMid = desc.AuthorMid;
                    creatorMetaUpdated = true;
                }
                if (!string.IsNullOrEmpty(desc.ExternalAuthorId) && string.IsNullOrEmpty(feed.catalogMedia.ExternalAuthorId))
                {
                    feed.catalogMedia.ExternalAuthorId = desc.ExternalAuthorId;
                    creatorMetaUpdated = true;
                }
                if (!string.IsNullOrEmpty(desc.ExternalModeId) && string.IsNullOrEmpty(feed.catalogMedia.ExternalModeId))
                {
                    feed.catalogMedia.ExternalModeId = desc.ExternalModeId;
                    creatorMetaUpdated = true;
                }
                if (!string.IsNullOrEmpty(desc.AuthorAvatarUrl) && string.IsNullOrEmpty(feed.catalogMedia.Avatar))
                {
                    feed.catalogMedia.Avatar = desc.AuthorAvatarUrl;
                    creatorMetaUpdated = true;
                }
            }
            if (creatorMetaUpdated)
                topBar?.RefreshCreatorMetadata();

            string descMediaKey = CurrentPerVideoMediaKey(feed, desc);
            bool restoredEmbyPage = desc.Source == RemoteMediaRules.EmbySourceId && desc.PartPage > 1 &&
                PerVideoSettingsStore.Instance.AdoptEmbyPage(descMediaKey, desc.PartPage);
            string descFilename = ResolveAutoDetectFilename(feed, null, desc);
            if (!hasPartMetadataDefaults)
            {
                StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                    desc.ViewType,
                    movieInitialFeedViewType,
                    feed.catalogMedia?.Projection,
                    desc.StereoMode,
                    feed.catalogMedia?.Native == true,
                    feed.catalogMedia?.Layout,
                    out partMetadataDefaultProj,
                    out partMetadataDefaultLayout);
                hasPartMetadataDefaults = true;
            }
            int descDefaultProj = partMetadataDefaultProj;
            int descDefaultLayout = partMetadataDefaultLayout;

            var descEff = ResolveCurrentPartFormat(
                descMediaKey, descFilename,
                plugin ? plugin.ActiveVideoWidth : 0,
                plugin ? plugin.ActiveVideoHeight : 0,
                descDefaultProj,
                descDefaultLayout,
                out bool usedAutoDetect);

            if (usedAutoDetect)
                manualFormat = descEff.ManualFormat;
            if (usedAutoDetect || !manualProjectionOverride)
                feed.view_type = ProjectionToViewType(descEff.ProjectionCode);
            sourcePanorama = descEff.IsVr;
            PreferFlatPreviewForCurrentFeed = descEff.PreferFlatPreview;
            plugin?.SetStereoEyeSwap(descEff.IsStereo && descEff.EyesSwapped);
            var proj = ProjectionOf(feed);
            Relighted.SetCurrentVideoSupportsFloorProjection(proj == MyVulkanSurfacePlugin.VideoProjection.Flat);
            plugin?.SetProjection(proj);
            PlayerApp.GetPanoModeController()?.SyncProjectionUI(proj);
            if (desc.Parts != null && desc.Parts.Count > 0)
            {
                SetOnlineParts(desc.Parts, desc.Cid, desc.PartPage);
            }
            else if (!preserveExistingParts)
            {
                SyncPartLabelsAndNotify();
            }
            if (feed.spatialCache != null && observedCache != null && !string.IsNullOrEmpty(feed.spatialCache.Id))
                feed.spatialCache = observedCache.FindJob(feed.spatialCache.Id) ?? feed.spatialCache;
            if (feed.catalogMedia?.Source == "bilibili" && !desc.IsBilibiliLive)
            {
                feed.catalogMedia = ResolvePartScopedMedia(feed.catalogMedia);
                if (feed.spatialCache?.Media?.CanonicalKey != feed.catalogMedia.CanonicalKey)
                    feed.spatialCache = observedCache?.Find(feed.catalogMedia);
            }
            string finalDescMediaKey = CurrentPerVideoMediaKey(feed, desc);
            PlaybackControlsController.Instance?.RefreshResolvedMediaMetadata(
                feed,
                finalDescMediaKey,
                desc,
                feed.catalogMedia?.LibraryId ?? "",
                feed.catalogMedia?.DeviceFilePath ?? "",
                feed.catalogMedia?.IsPcFile == true,
                feed.catalogMedia?.IsPcFile == true ? (feed.catalogMedia.Value ?? "") : "",
                reloadSettings: restoredEmbyPage);
            if (!preserveExistingParts || decoderTrack == null)
            {
                ConfigureFlatStart(feed, descEff.IsStereo, LayoutToStereoMode(descEff.StereoLayout), feed.spatialCache);
            }
            stereoPartIdentitySynced = true;
            stereoSyncedMediaKey = finalDescMediaKey ?? "";
            plugin?.NotifyFormatChanged();
        }

        void ReevaluateAutoDetectAfterPartsLoaded()
        {
            if (!inFeed || !plugin || CurrentPlayingFeed == null || !IsStereoPartIdentitySynced ||
                stereoFromConvertedTrack || explicitForce2D || stereoOverrideState.HasPersistedOverride)
                return;

            // Only re-evaluate when the current playing CID/Page is actually verified in the parts list;
            // never borrow an unmatched first part's label!
            if (!TryResolveVerifiedOnlinePartLabel(CurrentPlayingFeed, originalDescriptor, out _))
                return;

            string candidate = ResolveAutoDetectFilename(CurrentPlayingFeed, ticket, originalDescriptor);
            int w = plugin.ActiveVideoWidth;
            int h = plugin.ActiveVideoHeight;
            string mediaKey = CurrentActivePerVideoMediaKey();
            // Protect any persisted per-video manual format/packing (including one just saved before parts arrived).
            if (TryGetSavedStereoOverride(mediaKey, candidate, w, h, out _))
                return;

            bool hadPriorAutoDetect = stereoOverrideState.HasAutoDetect;
            var detected = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
            {
                Filename = candidate,
                VideoWidth = w,
                VideoHeight = h
            }, CurrentAutoDetectOptions);

            // If there was neither a stale shared-title detection to revoke nor a new part signal,
            // leave projection/layout untouched (never exit VR sphere or downgrade native stereo).
            if (!hadPriorAutoDetect && detected.SignalSource == StereoDetectSignalSource.Default)
            {
                plugin.RefreshDisplayAspect();
                return;
            }

            // Always drop any stale shared-title Layer 3 detection from before the multi-part list arrived;
            // Layer 1 (Session Manual) and Layer 2 (Persisted Override) stay completely untouched.
            stereoOverrideState.ClearAutoDetect();
            if (detected.SignalSource != StereoDetectSignalSource.Default)
                stereoOverrideState.ApplyAutoDetect(detected);

            int defaultProj, defaultLayout;
            if (hasPartMetadataDefaults)
            {
                defaultProj = partMetadataDefaultProj;
                defaultLayout = partMetadataDefaultLayout;
            }
            else
            {
                StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                    originalDescriptor?.ViewType,
                    CurrentPlayingFeed.view_type,
                    CurrentPlayingFeed.catalogMedia?.Projection,
                    originalDescriptor?.StereoMode,
                    CurrentPlayingFeed.catalogMedia?.Native == true,
                    CurrentPlayingFeed.catalogMedia?.Layout,
                    out defaultProj,
                    out defaultLayout);
            }

            var eff = stereoOverrideState.ResolveEffective(
                defaultProj, defaultLayout, StereoPacking.Auto,
                defaultEyesSwapped: false,
                defaultPreferFlat: explicitForce2D && defaultProj != 0);

            var effFmt = StereoAutoDetectRules.ComposeFormat(eff.ProjectionCode, eff.StereoLayout, (int)eff.Packing);
            StereoAutoDetectRules.DecomposeFormat(effFmt, out int p, out int l, out int pk, out string pName, out string sName);
            var effResult = new StereoAutoDetectResult
            {
                Format = effFmt,
                ProjectionCode = p,
                StereoLayout = l,
                PackingCode = pk,
                ProjectionName = pName,
                StereoModeName = sName,
                EyesSwapped = eff.EyesSwapped,
                SignalSource = eff.Source,
                Confidence = detected.Confidence,
                Reason = detected.Reason
            };
            lastStereoDetectResult = effResult;
            PreferFlatPreviewForCurrentFeed = eff.PreferFlatPreview;

            bool changed =
                eff.ProjectionCode != (int)plugin.Projection ||
                eff.StereoLayout != plugin.StereoLayout ||
                eff.EyesSwapped != plugin.StereoEyesSwapped;
            if (changed)
            {
                ApplyAutoDetectOverrideToRuntime(CurrentPlayingFeed, effResult, isManualOverride: false, syncPanoShell: true);
            }
            else
            {
                plugin.RefreshDisplayAspect();
                plugin.NotifyFormatChanged();
            }
        }

        IEnumerator ResolveBilibiliPartsBackground(IPlaybackSourceResolver resolver, CatalogMedia media, int version, long activeCid, int activePage)
        {
            if (resolver == null || media == null) yield break;
            List<PlaybackPartInfo> parts = null;
            yield return resolver.ResolveBilibiliParts(media, (list, _) => parts = list);
            if (version != selection || !inFeed || parts == null || parts.Count == 0) yield break;
            if (originalDescriptor != null && (originalDescriptor.Parts == null || originalDescriptor.Parts.Count == 0))
                originalDescriptor.Parts = parts;
            SetOnlineParts(parts, activeCid, activePage);
            if (onlineParts.Count > 1)
                ReevaluateAutoDetectAfterPartsLoaded();
        }

        static bool IsDescriptorFreshForCurrentAuth(PlaybackSourceDescriptor desc)
        {
            if (desc == null) return true;
#if ABPLAYER_PICO
            if (desc.Douyin != null) return PlayerApp.GetNetworkManager()?.ExternalClient?.IsCurrent(desc.Douyin) == true;
#endif
            if (string.Equals(desc.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
            {
                var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
                return bili == null || desc.AuthVersion == bili.AuthVersion;
            }
            if (string.Equals(desc.Source, RemoteMediaRules.CloudDriveSourceId, StringComparison.Ordinal))
            {
                var cs = PlayerApp.GetNetworkManager()?.CloudDrives;
                return cs == null || desc.AuthVersion == cs.AuthVersion;
            }
            if (string.Equals(desc.Source, RemoteMediaRules.EmbySourceId, StringComparison.Ordinal))
            {
                var es = PlayerApp.GetNetworkManager()?.EmbyServers;
                return es == null || desc.AuthVersion == es.AuthVersion;
            }
            return true;
        }

        IEnumerator OpenSelected(Feed feed, int version, bool forceRefresh = false)
        {
            // A detached PC cache is encoded SBS/OU, but its source was ordinary flat.
            // Keep the layout while selecting one eye when 2.5D is off.
            if (feed.spatialCache != null && observedCache != null && !string.IsNullOrEmpty(feed.spatialCache.Id))
                feed.spatialCache = observedCache.FindJob(feed.spatialCache.Id) ?? feed.spatialCache;
            if ((feed.spatialCache?.Full == true || (play3DClick && feed.spatialCache?.Realtime == true)) &&
                feed.catalogMedia?.Native != true &&
                feed.catalogMedia?.Uri?.StartsWith("spatial:", StringComparison.Ordinal) == true)
            {
                ConfigureFlatStart(feed, false, "mono", feed.spatialCache, allowPcWithoutOriginal: true);
                stereoFromConvertedTrack = true;
                feed.stereo_mode = feed.spatialCache.Layout;
                SetStereo(feed.stereo_mode);
                resolving = false;
                resumeSeconds = requestedResume = LoadSavedResumeSeconds(feed, null);
                OpenConvertedCacheDecoder(feed.spatialCache);
                if (!stereo) SetConvertedEye(true);
                yield break;
            }
            // 1. Pre-built descriptor (external launch or pre-resolved multi-track source).
            if (!forceRefresh && feed.sourceDescriptor != null && feed.sourceDescriptor.HasVideo &&
                IsDescriptorFreshForCurrentAuth(feed.sourceDescriptor))
            {
                ApplyResolvedDescriptor(feed, feed.sourceDescriptor);
                double extStartSec = feed.sourceDescriptor.StartPositionMs > 500L
                    ? feed.sourceDescriptor.StartPositionMs / 1000d
                    : 0d;
                bool localExternalResume = feed.isExternalLaunch &&
                    !string.IsNullOrEmpty(DeviceFolderRules.ExternalLocalResumeId(feed.sourceDescriptor.PrimaryVideoUrl));
                resumeSeconds = requestedResume = feed.sourceDescriptor.Source == RemoteMediaRules.EmbySourceId
                    ? extStartSec
                    : feed.isExternalLaunch
                        ? (extStartSec > 0d ? extStartSec : (localExternalResume ? RemoteMediaRules.SanitizeResumeSeconds(LoadSavedResumeSeconds(feed, feed.sourceDescriptor), feed.sourceDescriptor.DurationSeconds) : 0d))
                        : (extStartSec > 0d ? extStartSec : LoadSavedResumeSeconds(feed, feed.sourceDescriptor));
                nextSave = Time.realtimeSinceStartupAsDouble + 5;
                resolving = false;
                if (stereoFromConvertedTrack && feed.spatialCache != null) OpenConvertedCacheDecoder(feed.spatialCache);
                else OpenDescriptorDecoder(feed.sourceDescriptor);
                yield break;
            }

            string url = feed.GetBestVideoUrl();
            NetworkManager.AvmPlayback resolved = null;
            if (feed.avmMovieId > 0)
            {
                var catalog = PlayerApp.GetNetworkManager();
                if (catalog != null) yield return catalog.ResolvePlayback(feed, plan => resolved = plan);
                url = resolved?.CurrentPart?.Url;
            }
            else if (feed.catalogMedia != null && PlaybackSourceResolverRegistry.Current is IPlaybackSourceResolver resolver)
            {
                int reqPage = feed.requestedPart > 0 ? feed.requestedPart : 0;
                string desiredQuality = plugin?.CurrentQualityKey ?? "auto";
                PlaybackSourceDescriptor onlineDesc = null;
                if (!forceRefresh && preloadMediaKey != null)
                    yield return TryConsumePreloadedOnlineSource(feed.catalogMedia, reqPage, desiredQuality, d => onlineDesc = d);
                if (version != selection || !inFeed) yield break;
                if (onlineDesc == null)
                    yield return resolver.ResolveOnlineSource(feed.catalogMedia, reqPage, desiredQuality, d => onlineDesc = d, forceRefresh: forceRefresh);
                if (version != selection || !inFeed) yield break;
                if (onlineDesc != null && !IsDescriptorFreshForCurrentAuth(onlineDesc))
                {
                    onlineDesc = null;
                    yield return resolver.ResolveOnlineSource(feed.catalogMedia, reqPage, desiredQuality, d => onlineDesc = d, forceRefresh: true);
                    if (version != selection || !inFeed) yield break;
                    if (onlineDesc != null && !IsDescriptorFreshForCurrentAuth(onlineDesc))
                    {
                        resolving = false;
                        yield break;
                    }
                }
                if (onlineDesc != null && string.IsNullOrEmpty(onlineDesc.Error) && onlineDesc.HasVideo)
                {
                    ApplyResolvedDescriptor(feed, onlineDesc);
                    if (!onlineDesc.IsBilibiliLive && string.Equals(feed.catalogMedia.Source, "bilibili", StringComparison.OrdinalIgnoreCase) &&
                        (onlineDesc.Parts == null || onlineDesc.Parts.Count == 0))
                    {
                        StartCoroutine(ResolveBilibiliPartsBackground(resolver, feed.catalogMedia, version, onlineDesc.Cid, onlineDesc.PartPage));
                    }
                    if (feed.catalogMedia.Source == RemoteMediaRules.CloudDriveSourceId &&
                        RemoteMediaRules.TryParseCloudItemUri(feed.catalogMedia.Uri, out string cDriveId, out string cItemId))
                    {
                        PlayerApp.GetNetworkManager()?.CloudDrives?.RecordRecent(cDriveId, cItemId, feed.catalogMedia.Title, feed.catalogMedia.FileBytes);
                    }
                    else if (feed.catalogMedia.Source == DeviceFolderRules.SourceId)
                    {
                        PlayerApp.GetNetworkManager()?.Catalog?.RecordDeviceFolderRecent(feed.catalogMedia);
                    }
                    else if (feed.catalogMedia.Source == SmbRules.SourceId &&
                        SmbRules.TryParseCatalogItemUri(feed.catalogMedia.Uri, out string smbSrvId, out string smbShare, out string smbRel))
                    {
                        PlayerApp.GetNetworkManager()?.SmbServers?.RecordRecent(smbSrvId, smbShare, smbRel, feed.catalogMedia.Title, feed.catalogMedia.FileBytes);
                    }
                    resumeSeconds = requestedResume = OnlineStartSeconds(feed, onlineDesc);
                    nextSave = Time.realtimeSinceStartupAsDouble + 5;
                    resolving = false;
                    if (stereoFromConvertedTrack && (feed.spatialCache?.Full == true || feed.spatialCache?.Realtime == true))
                        OpenConvertedCacheDecoder(feed.spatialCache);
                    else
                        OpenDescriptorDecoder(onlineDesc);
                    yield break;
                }
                if (onlineDesc != null && !string.IsNullOrEmpty(onlineDesc.Error) && string.IsNullOrEmpty(url))
                {
                    ConfigureFlatStart(feed, feed.catalogMedia.Native, feed.catalogMedia.Layout, feed.spatialCache,
                        allowPcWithoutOriginal: true);
                    if (stereoFromConvertedTrack && (feed.spatialCache?.Full == true || feed.spatialCache?.Realtime == true))
                    {
                        // Online Bilibili API is unreachable, but a completed LAN 3D cache exists: play it cleanly.
                        originalUrl = observedCache.Spatial.Stream2DUrl(feed.catalogMedia.Source, feed.catalogMedia.Uri);
                        resumeSeconds = requestedResume = LoadSavedResumeSeconds(feed, null);
                        nextSave = Time.realtimeSinceStartupAsDouble + 5;
                        resolving = false;
                        OpenConvertedCacheDecoder(feed.spatialCache);
                        yield break;
                    }
                    resolving = false;
                    SyncPartLabelsAndNotify();
                    plugin.Fail(onlineDesc.Error);
                    yield break;
                }
            }

            if (version != selection || !inFeed)
            {
                // A ticket can be issued while the user is already on another page.
                if (resolved != null) PlayerApp.GetNetworkManager()?.SavePlayback(resolved, resolved.ResumeSeconds, 0, 0, true, false);
                yield break;
            }
            ticket = resolved;
            resumeSeconds = requestedResume = ticket?.ResumeSeconds ?? LoadSavedResumeSeconds(feed, null);
            nextSave = Time.realtimeSinceStartupAsDouble + 5;
            resolving = false;
            if (!string.IsNullOrEmpty(resolved?.Error))
            {
                if (resolved.Parts.Count > 0) PlayerApp.GetNetworkManager()?.SavePlayback(resolved, 0, 0, 0, true, false);
                ticket = null;
                SyncPartLabelsAndNotify();
                string err = resolved.Error;
                if (feed.catalogMedia?.IsPcFile == true && resolved.HttpStatus == 404)
                {
                    var repo = PlayerApp.GetNetworkManager()?.Catalog;
                    if (repo != null && repo.RemovePcFolderRecent(feed.catalogMedia.FileId, feed.catalogMedia.LibraryId))
                    {
                        err = "该视频已取消共享或不存在，已从最近播放移除";
                        CatalogHomeView.Instance?.Feedback(err);
                    }
                }
                plugin.Fail(err);
                yield break;
            }
            if (feed.avmMovieId > 0 && ticket != null && ticket.Parts.Count > 0)
            {
                SyncPartLabelsAndNotify();
                ApplyResolvedAvmPart(feed, ticket, out string urlToOpen);
                if (feed.catalogMedia?.IsPcFile == true)
                    PlayerApp.GetNetworkManager()?.Catalog?.RecordPcFolderRecent(feed.catalogMedia);
                OpenAvmPartUrl(urlToOpen);
                yield break;
            }
            originalUrl = url;
            string directMediaKey = CurrentPerVideoMediaKey(feed, null);
            string directFilename = ResolveAutoDetectFilename(feed, null, null);
            if (!hasPartMetadataDefaults)
            {
                StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                    null,
                    movieInitialFeedViewType,
                    feed.catalogMedia?.Projection,
                    null,
                    feed.catalogMedia?.Native ?? currentPartNative,
                    feed.catalogMedia?.Layout ?? feed.stereo_mode,
                    out partMetadataDefaultProj,
                    out partMetadataDefaultLayout);
                hasPartMetadataDefaults = true;
            }
            int directDefProj = partMetadataDefaultProj;
            int directDefLayout = partMetadataDefaultLayout;
            var directEff = ResolveCurrentPartFormat(
                directMediaKey, directFilename,
                plugin ? plugin.ActiveVideoWidth : 0,
                plugin ? plugin.ActiveVideoHeight : 0,
                directDefProj, directDefLayout,
                out bool directApplied);
            if (directApplied)
                manualFormat = directEff.ManualFormat;
            if (directApplied || !manualProjectionOverride)
                feed.view_type = ProjectionToViewType(directEff.ProjectionCode);
            sourcePanorama = directEff.IsVr;
            PreferFlatPreviewForCurrentFeed = directEff.PreferFlatPreview;
            plugin?.SetStereoEyeSwap(directEff.IsStereo && directEff.EyesSwapped);
            ConfigureFlatStart(feed, directEff.IsStereo, LayoutToStereoMode(directEff.StereoLayout),
                feed.spatialCache, allowPcWithoutOriginal: string.IsNullOrEmpty(url));
            stereoPartIdentitySynced = true;
            stereoSyncedMediaKey = directMediaKey ?? "";
            originalDescriptor = !string.IsNullOrEmpty(url)
                ? PlaybackSourceDescriptor.FromSingleUrl(CurrentResumeIdentity(feed), feed.catalogMedia?.Source ?? "", url,
                    seekable: feed.seekable, bypassCache: false)
                : null;
            if (stereoFromConvertedTrack && (feed.spatialCache?.Full == true || feed.spatialCache?.Realtime == true))
                OpenConvertedCacheDecoder(feed.spatialCache);
            else
                OpenDecoder(url);
        }

        void OpenDescriptorDecoder(PlaybackSourceDescriptor descriptor)
        {
            if (descriptor == null || !descriptor.HasVideo)
            {
                plugin.Fail("此视频没有可用的播放地址");
                return;
            }
            plugin.SetProjection(ProjectionOf(CurrentPlayingFeed));
            bool seekable = CurrentPlayingFeed.seekable && descriptor.Seekable;
            CurrentPlayingFeed.seekable = seekable;
            long directStartMs = Application.platform == RuntimePlatform.Android && seekable && resumeSeconds > 0
                ? (long)Math.Round(resumeSeconds * 1000d) : 0L;
            if (!CurrentPlayingFeed.isExternalLaunch && MediaHeaders(descriptor.PrimaryVideoUrl) is { } headers)
            {
                descriptor.VideoTrack.StrictOriginHeaders = true;
                descriptor.VideoTrack.HeaderScopeOrigin = descriptor.PrimaryVideoUrl;
                descriptor.VideoTrack.Headers["X-Access-Token"] = headers["X-Access-Token"];
            }
            plugin.PlayDescriptor(descriptor, CurrentPlayingFeed.uuid, null, directStartMs);
            if (directStartMs > 0) resumeSeconds = 0;
            plugin.SetNativeEyeFlatten(0f);
            plugin.SetSeekAvailable(seekable);
            if (resumeSeconds > 0 && seekable && plugin.PlaybackError == null) plugin.SetResumeTransitionActive(true);
            if (suspended != Suspension.None || !playIntent) plugin.Pause();
            UpdateCacheLabel();
            RefreshPlaybackState();
        }

        static Dictionary<string,string> MediaHeaders(string url)
        {
            var network = PlayerApp.GetNetworkManager();
            return network ? network.Connections.MediaHeaders(network.avmOrigin, url) : null;
        }

        void OpenDecoder(string url)
        {
            plugin.SetProjection(ProjectionOf(CurrentPlayingFeed));
            var headers = MediaHeaders(url);
            long directStartMs = Application.platform == RuntimePlatform.Android && CurrentPlayingFeed.seekable && resumeSeconds > 0
                ? (long)Math.Round(resumeSeconds * 1000d) : 0L;
            plugin.PlaySingleItem(url, CurrentPlayingFeed.uuid, Guid.NewGuid().ToString("N"), headers, directStartMs);
            if (directStartMs > 0) resumeSeconds = 0;
            plugin.SetNativeEyeFlatten(0f);
            plugin.SetSeekAvailable(CurrentPlayingFeed.seekable);
            if (resumeSeconds > 0 && plugin.PlaybackError == null) plugin.SetResumeTransitionActive(true);
            if (suspended != Suspension.None || !playIntent) plugin.Pause();
            UpdateCacheLabel();
            RefreshPlaybackState();
        }

        void UpdateCacheLabel()
        {
            if (CurrentPlayingFeed == null || plugin.PlaybackError != null) return;
            string title = CurrentPlayingFeed.title ?? "";
            if (originalDescriptor?.IsBilibiliLive == true) title += " · 直播中";
            else if (!CurrentPlayingFeed.seekable)
                title += " · 3D 缓存中 " + Mathf.Clamp(Mathf.RoundToInt(CurrentPlayingFeed.cacheProgress * 100), 0, 99) + "% · 全缓后可拖动";
            var pano = PlayerApp.GetPanoModeController();
            if (pano && pano.videoTitle) pano.videoTitle.text = title;
        }

        static int Layout(string layout) => StereoAutoDetectRules.ParseStereoLayoutName(layout);
        internal static MyVulkanSurfacePlugin.VideoProjection ProjectionOf(Feed feed)
        {
            string source = feed.view_type ?? "";
            if (source.IndexOf("360", StringComparison.OrdinalIgnoreCase) >= 0 ||
                source.Equals("equirectangular", StringComparison.OrdinalIgnoreCase))
                return MyVulkanSurfacePlugin.VideoProjection.Equirect360;
            return feed.IsVR180() ? MyVulkanSurfacePlugin.VideoProjection.Equirect180 : MyVulkanSurfacePlugin.VideoProjection.Flat;
        }
        static void SetStereo(string layout) => MyVulkanSurfacePlugin.Instance?.SetStereoLayout(Layout(layout));

        void CancelResolution()
        {
            Cancel2DRefresh();
            selection++;
            resolving = false;
            pendingPartIndex = -1;
        }

        public void RefreshPlaybackState()
        {
            bool frame = inFeed && plugin && plugin.HasFrame && !plugin.resumeTransitionActive;
            if (frame && PlayerApp.GetUIController() is UIController controls) controls.isFirstVideoLoaded = true;
            isCurrentVideoReadyAndPlaying.Value = frame && plugin.IsPlaying.Value;
            Relighted.SetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying(!frame);
            var ui = PlayerApp.GetVideoUIManager();
            ui?.SetVideoContentVisible(frame);
            ui?.SetLoading(inFeed && (resolving || (plugin && (plugin.IsLoading || plugin.resumeTransitionActive))));
        }

        public void Play()
        {
            playIntent = true;
            if (!inFeed || CurrentPlayingFeed == null || resolving || suspended != Suspension.None) return;
            if (reachedEnd || plugin.PlaybackError != null || string.IsNullOrEmpty(plugin.currentTrackedPlaySessionId))
            {
                string retrySrc = CurrentPlayingFeed.catalogMedia?.Source;
                if (plugin.PlaybackError != null &&
                    (retrySrc == "bilibili" || RemoteMediaRules.IsRemoteMediaSource(retrySrc)) &&
                    !CurrentPlayingFeed.isExternalLaunch &&
                    CurrentPlayingFeed.avmMovieId <= 0)
                {
                    if (retrySrc == "bilibili")
                        PlayerApp.GetNetworkManager()?.Catalog?.Bilibili?.InvalidateDashCache(originalDescriptor?.Bvid ?? "", CurrentPartCid);
                    CurrentPlayingFeed.sourceDescriptor = null;
                    forceRefreshNextResolve = true;
                }
                pendingExplicitForce2D = explicitForce2D;
                PlayFeed(CurrentPlayingFeed, CurrentPlayingIndex);
            }
            else
            {
                plugin.Play();
                PlayerApp.GetUIController()?.OnUserPauseChanged(false);
                ReportEmbyProgress(plugin.PositionMs, isPaused: false, eventName: "unpause");
            }
        }

        public void Pause()
        {
            playIntent = false;
            PlaybackControlsController.Instance?.CancelHoldSpeed(requireRelease: true);
            ReportBilibiliHeartbeat();
            ReportEmbyProgress(plugin ? plugin.PositionMs : 0L, isPaused: true, eventName: "pause");
            SaveProgress();
            plugin?.Pause();
            PlayerApp.GetUIController()?.OnUserPauseChanged(true);
        }

        PlaybackSourceDescriptor ActiveEmbyDescriptor()
        {
            var d = plugin?.ActiveDescriptor ?? originalDescriptor;
            return d != null && d.Source == RemoteMediaRules.EmbySourceId && !string.IsNullOrEmpty(d.EmbyItemId) ? d : null;
        }

        void TickEmbySessionReporting(double now)
        {
            var desc = ActiveEmbyDescriptor();
            if (desc == null || !plugin || !plugin.HasFrame || resolving) return;
            string key = $"{desc.EmbyServerId}|{desc.EmbyItemId}|{desc.EmbyPlaySessionId}";
            long posMs = plugin.PositionMs;
            if (!embyPlayingReported || lastEmbySessionKey != key)
            {
                embyPlayingReported = true;
                lastEmbySessionKey = key;
                lastEmbyTickPosMs = posMs;
                nextEmbyProgressAt = now + 15d;
                var net = PlayerApp.GetNetworkManager();
                if (net != null) net.StartCoroutine(net.EmbyClient.ReportSessionState("/Sessions/Playing", desc, posMs, false));
                return;
            }
            bool jumped = lastEmbyTickPosMs >= 0L && Math.Abs(posMs - lastEmbyTickPosMs) > 3500L;
            lastEmbyTickPosMs = posMs;
            if (jumped || now >= nextEmbyProgressAt)
            {
                nextEmbyProgressAt = now + 15d;
                ReportEmbyProgress(posMs, isPaused: false, eventName: jumped ? "timeupdate" : "");
            }
        }

        void ReportEmbyProgress(long positionMs, bool isPaused, string eventName)
        {
            if (!embyPlayingReported) return;
            var desc = ActiveEmbyDescriptor();
            if (desc == null) return;
            var net = PlayerApp.GetNetworkManager();
            if (net != null) net.StartCoroutine(net.EmbyClient.ReportSessionState("/Sessions/Playing/Progress", desc, positionMs, isPaused, eventName));
        }

        void ReportEmbyStopped(long positionMs)
        {
            if (!embyPlayingReported) return;
            embyPlayingReported = false;
            lastEmbySessionKey = "";
            lastEmbyTickPosMs = -1L;
            var desc = ActiveEmbyDescriptor();
            if (desc == null) return;
            var net = PlayerApp.GetNetworkManager();
            if (net != null) net.StartCoroutine(net.EmbyClient.ReportSessionState("/Sessions/Playing/Stopped", desc, positionMs, false));
        }

        public void TogglePlayPause()
        {
            if (playIntent && !reachedEnd && plugin && plugin.PlaybackError == null) Pause();
            else Play();
        }

        public void PauseOnLeaveFeedView()
        {
            PlaybackControlsController.Instance?.OnLeaveFeedView();
            CatalogHomeView.Instance?.Presentation?.CaptureReturnFrame(plugin);
            CancelResolution();
            inFeed = false;
            // The terminal end event already sent the final heartbeat and cleared resume.
            if (!reachedEnd) SaveProgress(ended: true, finished: false, flushDisk: false);
            if (resumePrefsDirty) pendingPrefsFlushAt = Time.realtimeSinceStartupAsDouble + 0.55;
            PlayerApp.GetPanoModeController()?.TryExitPanoMode();
            plugin?.StopSession();
            plugin?.SetPlaybackSpeed(1.0f, persist: false);
            plugin?.SetStereoEyeSwap(false);
            plugin?.SetStereoLayout(0);
            plugin?.SetProjection(MyVulkanSurfacePlugin.VideoProjection.Flat);
            if (CurrentPlayingFeed?.sourceDescriptor?.IsBilibiliLive == true)
                topBar?.DanmakuController?.BindFeed(null);
            CurrentPlayingFeed = null;
            PreferFlatPreviewForCurrentFeed = false;
            BeginMovie(null, false, false);
            pendingExplicitForce2D = pendingExplicit3D = false;
            autoReResolveCount = 0;
            lastAutoReResolveAt = -1d;
            sustainedPlaySeconds = 0d;
            embyPlayingReported = false;
            lastEmbyTickPosMs = -1L;
            lastEmbySessionKey = "";
            forceRefreshNextResolve = false;
            currentPartNative = currentPartMonoOverride = false;
            onlineParts.Clear();
            onlinePartIndex = -1;
            pendingPartIndex = -1;
            ResetConversion(null);
            SyncPartLabelsAndNotify();
            ResetRandomStreamState();
            ClearAdjacentPreload();
            ClearActivePlaylist();
            CurrentPlayingIndex = -1;
            playIntent = false;
            PlayerApp.GetAppModel()?.SetCurrentFeed(null);
            RefreshPlaybackState();
        }

    }
}
