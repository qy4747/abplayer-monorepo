using System;
using System.Collections;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    public enum ServiceAvailability
    {
        Unconfigured = 0,
        Probing = 1,
        Online = 2,
        Offline = 3
    }

    public sealed class ServiceCapabilitySnapshot
    {
        public ServiceAvailability AvmStatus = ServiceAvailability.Unconfigured;
        public ServiceAvailability SpatialStatus = ServiceAvailability.Unconfigured;
        public bool IsAvmConfigured;
        public bool AvmEnabled = true;
        public bool CloudDriveEnabled = true;
        public bool EmbyEnabled = true;
        public string[] RailOrder = Array.Empty<string>();
        public string[] DisabledRailRoutes = Array.Empty<string>();
        public string RailSignature = "";
        public bool IsSpatialConfigured;
        public bool BilibiliLoggedIn;
        public string BilibiliUserName = "";
        public long BilibiliMid;

        public bool BilingualTranslate;
        public string TranslatorReason = "";
        public bool SpatialHealthKnown;
        public bool PhotoUploadRenderSupported;
        public PcEnhanceCapabilities Enhance = PcEnhanceCapabilities.Unavailable();
        // Navigation describes configured pages. Network actions additionally require availability.
        public bool CanBrowseAvm => IsAvmConfigured;
        public bool CanBrowsePcFolders => IsAvmConfigured;
        public bool CanShowAvmLibrary => IsAvmConfigured && AvmEnabled;
        public bool CanShowCloudDrive => CloudDriveEnabled;
        public bool CanShowEmby => EmbyEnabled;
        public bool IsAvmOnline => IsAvmConfigured && AvmStatus == ServiceAvailability.Online;
        public string ConversionError = "";
        public bool IsSpatialOnline => IsSpatialConfigured && SpatialStatus == ServiceAvailability.Online;
        public bool CanUseRtx3D => IsSpatialOnline && string.IsNullOrEmpty(ConversionError);
        public bool IsLegacyDesktopForComicUpload =>
            ComicStereoRules.IsLegacyDesktopForComicUpload(CanUseRtx3D, SpatialHealthKnown, PhotoUploadRenderSupported);
        public bool CanUsePcEnhance => IsSpatialOnline && Enhance != null && Enhance.Available;
        public bool CanShowTasks => IsSpatialConfigured && !IsRailRouteDisabled("tasks");
        public bool CanTranslate => IsSpatialOnline && BilingualTranslate;

        public bool IsRailRouteDisabled(string route) =>
            DisabledRailRoutes != null && Array.Exists(DisabledRailRoutes, r => string.Equals(r, route, StringComparison.Ordinal));

        public List<string> VisibleRailRoutes(bool hasExternalEndpoint) =>
            CatalogRailRules.ResolveVisibleRoutes(
                CatalogRailRules.ResolveOrderedRoutes(RailOrder),
                DisabledRailRoutes,
                IsAvmConfigured,
                hasExternalEndpoint,
                IsSpatialConfigured);
    }

    [Serializable]
    public sealed class PlaybackPartInfo
    {
        public int Page = 1;
        public long Cid;
        public long EpisodeId;
        // Null for non-PGC sources, empty for the main run, named for extras.
        public string PgcSection;
        public long PgcPublishTime;
        public int AvmFileId;
        public string Label = "";
        public double DurationSeconds;
        public string Url = "";
    }

    [Serializable]
    public sealed class PlaybackSubtitleOption
    {
        public string Id = "";
        public string Language = "";
        public string Label = "";
        public string Url = "";
        public bool IsAi;
    }

    [Serializable]
    public sealed class PlaybackQualityOption
    {
        public string Key = "";
        public string Label = "";
        public int Qn;
        public int Width;
        public int Height;
        public float Fps;
        public bool Available = true;
        public bool RequiresLogin;
        public bool RequiresVip;
    }

    [Serializable]
    public sealed class PlaybackTrackSpec
    {
        public List<string> Urls = new();
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public string MimeType = "";
        public string Codec = "";
        public int Width;
        public int Height;
        public float Fps;
        public long Bandwidth;
        public long DurationMs;
        public string CacheKey = "";
        public bool BypassCache = true;
        public bool StrictOriginHeaders;
        public string HeaderScopeOrigin = "";

        public JObject ToJson()
        {
            return new JObject
            {
                ["urls"] = PlaybackSourceDescriptor.SanitizeUrlArray(Urls),
                ["headers"] = PlaybackSourceDescriptor.SanitizeHeaderObject(Headers),
                ["mimeType"] = MimeType ?? "",
                ["codec"] = Codec ?? "",
                ["width"] = Width,
                ["height"] = Height,
                ["fps"] = Fps,
                ["bandwidth"] = Bandwidth,
                ["durationMs"] = DurationMs,
                ["cacheKey"] = CacheKey ?? "",
                ["bypassCache"] = BypassCache,
                ["strictOriginHeaders"] = StrictOriginHeaders,
                ["headerScopeOrigin"] = HeaderScopeOrigin ?? ""
            };
        }
    }

    [Serializable]
    public sealed class PlaybackDurlSegment
    {
        public List<string> Urls = new();
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public long DurationMs;
        public long SizeBytes;
        public bool BypassCache = true;
        public bool StrictOriginHeaders;
        public string HeaderScopeOrigin = "";

        public JObject ToJson()
        {
            return new JObject
            {
                ["urls"] = PlaybackSourceDescriptor.SanitizeUrlArray(Urls),
                ["headers"] = PlaybackSourceDescriptor.SanitizeHeaderObject(Headers),
                ["durationMs"] = DurationMs,
                ["sizeBytes"] = SizeBytes,
                ["bypassCache"] = BypassCache,
                ["strictOriginHeaders"] = StrictOriginHeaders,
                ["headerScopeOrigin"] = HeaderScopeOrigin ?? ""
            };
        }
    }

    [Serializable]
    public sealed class ExternalSubtitleSpec
    {
        public string Uri = "";
        public string Label = "";
        public string Language = "";
        public string MimeType = "";
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);

        public JObject ToJson()
        {
            return new JObject
            {
                ["uri"] = Uri ?? "",
                ["label"] = Label ?? "",
                ["language"] = Language ?? "",
                ["mimeType"] = MimeType ?? "",
                ["headers"] = PlaybackSourceDescriptor.SanitizeHeaderObject(Headers)
            };
        }
    }

    [Serializable]
    public sealed class PlaybackSourceDescriptor
    {
        public string ContentKey = "";
        public string Source = "";
        public string Bvid = "";
        public long Aid;
        public long Cid;
        public int PartPage = 1;
        public string PartLabel = "";
        public int AvmMovieId;
        public int AvmFileId;
        internal PcHdrRoute PcHdr;
        public string Title = "";
        public string Author = "";
        public long AuthorMid;
        public string ExternalAuthorId = "";
        public string ExternalModeId = "";
#if ABPLAYER_PICO
        [NonSerialized] internal DouyinSession Douyin;
#endif
        public string AuthorAvatarUrl = "";
        public string CoverUrl = "";
        public string ViewType = "";
        public string StereoMode = "";
        public string MimeType = "";
        public bool Seekable = true;
        public bool BypassCache = true;
        public bool IsExternalLaunch;
        public bool AllowPcRtx3D = true;
        public double DurationSeconds;
        public long StartPositionMs;
        public long BilibiliEpisodeId;
        public long BilibiliSeasonId;
        public long BilibiliLiveRoomId;
        internal bool LiveUnavailable;
        public string LivePreference = "auto";
        public bool IsBilibiliLive => BilibiliLiveRoomId > 0;
        public bool IsPgc;
        public int DeliveryId;
        public int AuthVersion;
        public string ActiveQuality = "";
        public string Error = "";
        public string EmbyServerId = "";
        public string EmbyItemId = "";
        public string EmbyPlaySessionId = "";
        public string EmbyMediaSourceId = "";
        public string EmbyPlayMethod = "";

        public PlaybackTrackSpec VideoTrack;
        public PlaybackTrackSpec AudioTrack;
        public PlaybackTrackSpec FallbackAudioTrack;
        public List<PlaybackDurlSegment> DurlSegments = new();
        public List<PlaybackPartInfo> Parts = new();
        public List<PlaybackQualityOption> Qualities = new();
        public List<ExternalSubtitleSpec> ExternalSubtitles = new();
        public List<PlaybackSubtitleOption> PlatformSubtitles = new();

        public bool HasVideo =>
            (VideoTrack != null && VideoTrack.Urls != null && VideoTrack.Urls.Count > 0 && !string.IsNullOrWhiteSpace(VideoTrack.Urls[0])) ||
            (DurlSegments != null && DurlSegments.Count > 0 && DurlSegments[0]?.Urls != null && DurlSegments[0].Urls.Count > 0);

        public bool IsDualTrack =>
            VideoTrack != null && VideoTrack.Urls != null && VideoTrack.Urls.Count > 0 &&
            AudioTrack != null && AudioTrack.Urls != null && AudioTrack.Urls.Count > 0;

        public bool IsDurl =>
            (VideoTrack == null || VideoTrack.Urls == null || VideoTrack.Urls.Count == 0) &&
            DurlSegments != null && DurlSegments.Count > 0;

        internal bool IsBilibiliDash => Source == "bilibili" && !IsExternalLaunch &&
            ContentKey?.StartsWith("bili:", StringComparison.Ordinal) == true &&
            !(DurlSegments?.Count > 0) && VideoTrack != null && HasVideo;

        // Keep a one-off retry local to its decoder. Cached and preloaded descriptors
        // must never acquire the trial flag, even when the user leaves before a frame.
        internal int? BilibiliTrialRevision;
        internal PlaybackSourceDescriptor ForBilibiliTrial()
        {
            var copy = (PlaybackSourceDescriptor)MemberwiseClone();
            copy.BilibiliTrialRevision = BilibiliPlaybackSettings.Revision;
            return copy;
        }

        public string PrimaryVideoUrl
        {
            get
            {
                if (VideoTrack?.Urls != null)
                {
                    for (int i = 0; i < VideoTrack.Urls.Count; i++)
                        if (!string.IsNullOrWhiteSpace(VideoTrack.Urls[i])) return VideoTrack.Urls[i];
                }
                if (DurlSegments != null && DurlSegments.Count > 0 && DurlSegments[0]?.Urls != null)
                {
                    for (int i = 0; i < DurlSegments[0].Urls.Count; i++)
                        if (!string.IsNullOrWhiteSpace(DurlSegments[0].Urls[i])) return DurlSegments[0].Urls[i];
                }
                return "";
            }
        }

        internal static bool IsForbiddenHeader(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return true;
            string trimmed = key.Trim();
            if (trimmed.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                return true;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c <= 0x20 || c >= 0x7f || c == ':') return true;
            }
            return false;
        }

        internal static JArray SanitizeUrlArray(IReadOnlyList<string> urls)
        {
            var urlsArr = new JArray();
            if (urls != null)
            {
                for (int i = 0; i < urls.Count; i++)
                    if (!string.IsNullOrWhiteSpace(urls[i])) urlsArr.Add(urls[i]);
            }
            return urlsArr;
        }

        internal static JObject SanitizeHeaderObject(IReadOnlyDictionary<string, string> headers)
        {
            var headersObj = new JObject();
            if (headers != null)
            {
                foreach (var kv in headers)
                {
                    if (kv.Value == null || IsForbiddenHeader(kv.Key)) continue;
                    string key = kv.Key.Trim();
                    string value = kv.Value.Replace("\r", "").Replace("\n", "").Replace("\0", "");
                    headersObj[key] = value;
                }
            }
            return headersObj;
        }

        public string ToNativeJson()
        {
            var root = new JObject
            {
                ["contentKey"] = ContentKey ?? "",
                ["source"] = Source ?? "",
                ["bvid"] = Bvid ?? "",
                ["aid"] = Aid,
                ["cid"] = Cid,
                ["partPage"] = PartPage,
                ["avmFileId"] = AvmFileId,
                ["title"] = Title ?? "",
                ["mimeType"] = MimeType ?? "",
                ["seekable"] = Seekable,
                ["live"] = IsBilibiliLive,
                ["bypassCache"] = BypassCache,
                ["isExternalLaunch"] = IsExternalLaunch,
                ["durationSeconds"] = DurationSeconds,
                ["startPositionMs"] = Math.Max(0L, StartPositionMs),
                ["deliveryId"] = DeliveryId,
                ["authVersion"] = AuthVersion,
                ["activeQuality"] = ActiveQuality ?? ""
            };
            if (PcHdr == PcHdrRoute.Original) root["picoHdrOriginal"] = true;
            if (IsBilibiliDash && (BilibiliTrialRevision.HasValue || BilibiliPlaybackSettings.OverseasCompatibility))
                root["bilibiliRangeCompat"] = true;
            if (VideoTrack != null) root["videoTrack"] = VideoTrack.ToJson();
            if (AudioTrack != null && AudioTrack.Urls != null && AudioTrack.Urls.Count > 0)
                root["audioTrack"] = AudioTrack.ToJson();
            if (FallbackAudioTrack != null && FallbackAudioTrack.Urls != null && FallbackAudioTrack.Urls.Count > 0)
                root["fallbackAudioTrack"] = FallbackAudioTrack.ToJson();
            if (DurlSegments != null && DurlSegments.Count > 0)
            {
                var segs = new JArray();
                for (int i = 0; i < DurlSegments.Count; i++)
                    if (DurlSegments[i] != null) segs.Add(DurlSegments[i].ToJson());
                root["durlSegments"] = segs;
            }
            if (ExternalSubtitles != null && ExternalSubtitles.Count > 0)
            {
                var subs = new JArray();
                for (int i = 0; i < ExternalSubtitles.Count; i++)
                    if (ExternalSubtitles[i] != null && !string.IsNullOrWhiteSpace(ExternalSubtitles[i].Uri))
                        subs.Add(ExternalSubtitles[i].ToJson());
                root["subtitles"] = subs;
            }
            return root.ToString(Formatting.None);
        }

        public static PlaybackSourceDescriptor FromSingleUrl(
            string contentKey,
            string source,
            string url,
            Dictionary<string, string> headers = null,
            bool seekable = true,
            bool bypassCache = false,
            string cacheKey = "",
            bool strictOriginHeaders = false,
            string mimeType = "")
        {
            var track = new PlaybackTrackSpec
            {
                MimeType = mimeType ?? "",
                CacheKey = cacheKey ?? "",
                BypassCache = bypassCache,
                StrictOriginHeaders = strictOriginHeaders
            };
            if (!string.IsNullOrWhiteSpace(url)) track.Urls.Add(url);
            if (headers != null)
            {
                foreach (var kv in headers)
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        track.Headers[kv.Key] = kv.Value;
            }
            return new PlaybackSourceDescriptor
            {
                ContentKey = string.IsNullOrWhiteSpace(contentKey) ? "url:" + ComputeShortHash(url ?? "") : contentKey,
                Source = source ?? "",
                MimeType = mimeType ?? "",
                Seekable = seekable,
                BypassCache = bypassCache,
                VideoTrack = track
            };
        }

        public static string ComputeShortHash(string input)
        {
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
            var sb = new StringBuilder(16);
            for (int i = 0; i < 8; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        public readonly struct LoadControlProfile
        {
            public readonly int MinBufferMs;
            public readonly int MaxBufferMs;
            public readonly int PlaybackBufferMs;
            public readonly int RebufferMs;
            public readonly int TargetBufferBytes;
            public readonly bool PrioritizeTimeOverSize;

            public LoadControlProfile(int minMs, int maxMs, int playMs, int rebufferMs, int targetBytes, bool prioritizeTime)
            {
                MinBufferMs = minMs;
                MaxBufferMs = maxMs;
                PlaybackBufferMs = playMs;
                RebufferMs = rebufferMs;
                TargetBufferBytes = targetBytes;
                PrioritizeTimeOverSize = prioritizeTime;
            }
        }

        public static bool IsLocalNetworkUrl(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return false;
            if (string.Equals(uri.Scheme, "file", StringComparison.OrdinalIgnoreCase)) return true;
            string host = (uri.Host ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(host)) return false;
            if (host == "localhost" || host == "::1" || host.EndsWith(".local", StringComparison.Ordinal) ||
                host.StartsWith("127.", StringComparison.Ordinal) ||
                host.StartsWith("10.", StringComparison.Ordinal) ||
                host.StartsWith("192.168.", StringComparison.Ordinal))
                return true;
            if (host.StartsWith("172.", StringComparison.Ordinal))
            {
                string[] parts = host.Split('.');
                if (parts.Length == 4 && int.TryParse(parts[1], out int second) && second >= 16 && second <= 31)
                    return true;
            }
            return false;
        }

        // Nominal 1x starting profile. Android also includes the audio rate, then adapts
        // to actual queued bytes, speed, heap headroom and stalls per decoder.
        public static LoadControlProfile ComputeLoadControlProfile(string source, string primaryUrl, long bandwidthBps,
            bool live = false, bool seekable = true)
        {
            long bw = Math.Max(0L, bandwidthBps);
            bool isLocal = string.Equals(source, "local", StringComparison.OrdinalIgnoreCase) || IsLocalNetworkUrl(primaryUrl);
            bool high = bw >= 25_000_000L || (isLocal && bw >= 18_000_000L);
            if (!live && seekable && Uri.TryCreate(primaryUrl, UriKind.Absolute, out var url) &&
                (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps) &&
                !url.AbsolutePath.Contains("/api/spatial/media/") &&
                !url.AbsolutePath.EndsWith("/compat/index.m3u8", StringComparison.Ordinal))
                return new LoadControlProfile(25000, 45000, high ? 1200 : 1000, 5000,
                    bw == 0 ? 96 * 1024 * 1024 :
                    (int)Math.Max(16 * 1024 * 1024, Math.Min(320 * 1024 * 1024, bw * 45000d * 1.125 / 8000)), false);
            if (high)
                return new LoadControlProfile(8000, 25000, 1200, 3000, 96 * 1024 * 1024, false);
            if (isLocal || bw >= 10_000_000L)
                return new LoadControlProfile(5000, 18000, 1000, 2500, 64 * 1024 * 1024, false);
            return new LoadControlProfile(2500, 10000, 800, 2000, -1, true);
        }
    }

    [Serializable]
    public sealed class ExternalLaunchRequest
    {
        internal bool FromBrowser;
        public int DeliveryId;
        public string Action = "";
        public string VideoUrl = "";
        public string AudioUrl = "";
        public string Title = "";
        public string MimeType = "";
        public bool Seekable = true;
        public long StartPositionMs;
        public bool HasExplicitAudioHeaders;
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> AudioHeaders = new(StringComparer.OrdinalIgnoreCase);
        public List<ExternalSubtitleSpec> Subtitles = new();

        static bool IsSensitiveAuthHeader(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            string trimmed = key.Trim();
            return trimmed.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-Access-Token", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-MediaBrowser-Token", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsSafeCrossOriginMediaHeader(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            string trimmed = key.Trim();
            return trimmed.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Referer", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Origin", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Accept", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase);
        }

        static bool HasSensitiveAuthHeader(Dictionary<string, string> map)
        {
            if (map == null) return false;
            foreach (var key in map.Keys)
                if (IsSensitiveAuthHeader(key)) return true;
            return false;
        }

        static bool HasCustomNonSafeHeader(Dictionary<string, string> map)
        {
            if (map == null) return false;
            foreach (var key in map.Keys)
                if (!string.IsNullOrWhiteSpace(key) && !IsSafeCrossOriginMediaHeader(key)) return true;
            return false;
        }

        static bool IsSameHttpOrigin(string urlA, string urlB)
        {
            if (string.IsNullOrWhiteSpace(urlA) || string.IsNullOrWhiteSpace(urlB)) return false;
            if (!Uri.TryCreate(urlA.Trim(), UriKind.Absolute, out var a) || !Uri.TryCreate(urlB.Trim(), UriKind.Absolute, out var b))
                return false;
            return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
                && a.Port == b.Port;
        }

        public PlaybackSourceDescriptor ToDescriptor()
        {
            bool isContentOrFile = !string.IsNullOrEmpty(VideoUrl) &&
                (VideoUrl.StartsWith("content://", StringComparison.OrdinalIgnoreCase) ||
                 VideoUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase));
            bool hasDual = !string.IsNullOrWhiteSpace(AudioUrl);
            bool sameOriginAudio = hasDual && IsSameHttpOrigin(VideoUrl, AudioUrl);
            bool videoHasAuth = HasSensitiveAuthHeader(Headers) || HasCustomNonSafeHeader(Headers);
            bool explicitAudioHeaders = HasExplicitAudioHeaders;
            bool prePopulatedAudioHeaders = AudioHeaders != null && AudioHeaders.Count > 0;

            var desc = new PlaybackSourceDescriptor
            {
                ContentKey = "ext:" + PlaybackSourceDescriptor.ComputeShortHash(VideoUrl + "|" + AudioUrl),
                Source = FromBrowser ? "web" : "external",
                Title = string.IsNullOrWhiteSpace(Title) ? "外部视频" : Title,
                MimeType = MimeType ?? "",
                Seekable = Seekable,
                BypassCache = true,
                IsExternalLaunch = true,
                StartPositionMs = Math.Max(0L, StartPositionMs),
                DeliveryId = DeliveryId,
                VideoTrack = new PlaybackTrackSpec
                {
                    MimeType = MimeType ?? "",
                    BypassCache = true,
                    StrictOriginHeaders = true
                }
            };
            if (!string.IsNullOrWhiteSpace(VideoUrl)) desc.VideoTrack.Urls.Add(VideoUrl);
            if (Headers != null)
            {
                foreach (var kv in Headers)
                    if (kv.Value != null && !PlaybackSourceDescriptor.IsForbiddenHeader(kv.Key))
                        desc.VideoTrack.Headers[kv.Key.Trim()] = kv.Value;
            }

            bool audioHasAuth = false;
            if (hasDual)
            {
                var audioTrack = new PlaybackTrackSpec
                {
                    BypassCache = true,
                    HeaderScopeOrigin = explicitAudioHeaders ? "" : (VideoUrl ?? "")
                };
                audioTrack.Urls.Add(AudioUrl);
                if (explicitAudioHeaders)
                {
                    if (AudioHeaders != null)
                    {
                        foreach (var kv in AudioHeaders)
                            if (kv.Value != null && !PlaybackSourceDescriptor.IsForbiddenHeader(kv.Key))
                                audioTrack.Headers[kv.Key.Trim()] = kv.Value;
                    }
                    audioHasAuth = HasSensitiveAuthHeader(audioTrack.Headers) || HasCustomNonSafeHeader(audioTrack.Headers);
                }
                else if (prePopulatedAudioHeaders)
                {
                    foreach (var kv in AudioHeaders)
                    {
                        if (kv.Value == null || PlaybackSourceDescriptor.IsForbiddenHeader(kv.Key)) continue;
                        if (!sameOriginAudio && !IsSafeCrossOriginMediaHeader(kv.Key)) continue;
                        audioTrack.Headers[kv.Key.Trim()] = kv.Value;
                    }
                    audioHasAuth = HasSensitiveAuthHeader(audioTrack.Headers) || HasCustomNonSafeHeader(audioTrack.Headers) || (videoHasAuth && sameOriginAudio);
                }
                else if (Headers != null)
                {
                    foreach (var kv in Headers)
                    {
                        if (kv.Value == null || PlaybackSourceDescriptor.IsForbiddenHeader(kv.Key)) continue;
                        if (!sameOriginAudio && !IsSafeCrossOriginMediaHeader(kv.Key)) continue;
                        audioTrack.Headers[kv.Key.Trim()] = kv.Value;
                    }
                    audioHasAuth = HasSensitiveAuthHeader(audioTrack.Headers) || HasCustomNonSafeHeader(audioTrack.Headers);
                }
                audioTrack.StrictOriginHeaders = true;
                desc.AudioTrack = audioTrack;
            }

            bool hasAuth = videoHasAuth || audioHasAuth;
            desc.AllowPcRtx3D = !FromBrowser && !isContentOrFile && !hasDual && !hasAuth;

            if (Subtitles != null)
            {
                for (int i = 0; i < Subtitles.Count; i++)
                    if (Subtitles[i] != null && !string.IsNullOrWhiteSpace(Subtitles[i].Uri))
                        desc.ExternalSubtitles.Add(Subtitles[i]);
            }
            return desc;
        }
    }

    public interface IPlaybackSourceResolver
    {
        ServiceCapabilitySnapshot Capabilities { get; }
        event Action<ServiceCapabilitySnapshot> CapabilitiesChanged;
        IEnumerator ResolveOnlineSource(CatalogMedia media, int partPage, string preferredQuality, Action<PlaybackSourceDescriptor> done, bool forceRefresh = false);
        IEnumerator ResolveBilibiliParts(CatalogMedia media, Action<List<PlaybackPartInfo>, string> done);
    }

    public static class PlaybackSourceResolverRegistry
    {
        static IPlaybackSourceResolver current;

        public static IPlaybackSourceResolver Current
        {
            get => current;
            set
            {
                if (ReferenceEquals(current, value)) return;
                current = value;
                Changed?.Invoke(current);
            }
        }

        public static event Action<IPlaybackSourceResolver> Changed;

        public static ServiceCapabilitySnapshot GetCapabilitiesOrDefault() =>
            current?.Capabilities ?? new ServiceCapabilitySnapshot();
    }
}
