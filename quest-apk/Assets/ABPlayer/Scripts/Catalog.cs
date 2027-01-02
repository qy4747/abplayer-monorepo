using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace ABPlayer
{
    public partial class NetworkManager
    {
        [SerializeField] public string spatialOrigin = "";
        [SerializeField] public string avmOrigin = "";
        MediaCatalogRepository repository;
        ExternalSourceStore externalSources;
        ExternalSourceClient externalClient;
        ExternalSourceClient loungeExternalClient;
        CloudDriveStore cloudDrives;
        CloudDriveClient cloudClient;
        EmbyStore embyServers;
        EmbyClient embyClient;
        SmbStore smbServers;
        SmbClient smbClient;
        Coroutine spatialPoll;
        Coroutine avmProbe;
        string appliedAvmToken = "";
        public ExternalSourceStore ExternalSources => externalSources ??= new ExternalSourceStore(
            Connections.IsPreview ? new Dictionary<string, string>() : null);
        internal ExternalSourceClient ExternalClient => externalClient ??= new ExternalSourceClient(ExternalSources);
        internal ExternalSourceClient LoungeExternalClient => loungeExternalClient ??= new ExternalSourceClient(ExternalSources, lounge: true);
        public CloudDriveStore CloudDrives => cloudDrives ??= new CloudDriveStore(
            Connections.IsPreview ? new Dictionary<string, string>() : null);
        internal CloudDriveClient CloudClient => cloudClient ??= new CloudDriveClient(CloudDrives);
        public EmbyStore EmbyServers => embyServers ??= new EmbyStore(
            Connections.IsPreview ? new Dictionary<string, string>() : null);
        internal EmbyClient EmbyClient => embyClient ??= new EmbyClient(EmbyServers);
        public SmbStore SmbServers => smbServers ??= new SmbStore(
            Connections.IsPreview ? new Dictionary<string, string>() : null);
        internal SmbClient SmbClient => smbClient ??= new SmbClient(SmbServers);
        public MediaCatalogRepository Catalog
        {
            get
            {
                if (repository == null)
                {
                    repository = new MediaCatalogRepository(this);
                    PlaybackSourceResolverRegistry.Current = repository;
                }
                return repository;
            }
        }
        void Start()
        {
            InitializeConnectionSettings();
            appliedAvmToken = Connections.TokenFor(avmOrigin);
            ExternalSources.RefreshLocalProviders(notify: true);
#if ABPLAYER_PICO && !UNITY_EDITOR
            OVRManager.InputFocusAcquired += OnExternalFocusReturned;
#endif
            var repo = Catalog;
            repo.SyncInitialAvailability();
            if (repo.Bilibili.LoggedIn)
                StartCoroutine(repo.Bilibili.VerifyPersistedSession());
            RestartSpatialPoll();
            RestartAvmProbe();
        }

        public void ApplyConnectionSettings()
        {
            string prevAvm = avmOrigin ?? "";
            string prevSpatial = spatialOrigin ?? "";
            string prevToken = appliedAvmToken ?? "";

            avmOrigin = Connections.AvmOrigin;
            spatialOrigin = Connections.SpatialOrigin;
            appliedAvmToken = Connections.TokenFor(avmOrigin);

            bool avmChanged = !string.Equals(prevAvm, avmOrigin, StringComparison.OrdinalIgnoreCase) ||
                              !string.Equals(prevToken, appliedAvmToken, StringComparison.Ordinal);
            bool spatialChanged = !string.Equals(prevSpatial, spatialOrigin, StringComparison.OrdinalIgnoreCase);

            var repo = Catalog;
            if (avmChanged)
            {
                repo.ResetAvm();
                Covers.ClearForOrigin(prevAvm);
                RestartAvmProbe();
            }
            else if (!string.IsNullOrWhiteSpace(avmOrigin) && repo.Capabilities.AvmStatus == ServiceAvailability.Offline)
            {
                RestartAvmProbe();
            }

            if (spatialChanged)
            {
                repo.ResetSpatial();
                Covers.ClearForOrigin(prevSpatial);
                RestartSpatialPoll();
            }
            else if (!string.IsNullOrWhiteSpace(spatialOrigin) && repo.Capabilities.SpatialStatus == ServiceAvailability.Offline)
            {
                RestartSpatialPoll();
            }

            repo.NotifyAvmEnabledChanged();
            ServiceConnectionsChanged?.Invoke(avmChanged, spatialChanged);
            ConnectionsChanged?.Invoke();
        }

        void RestartSpatialPoll()
        {
            if (spatialPoll != null) { StopCoroutine(spatialPoll); spatialPoll = null; }
            if (string.IsNullOrWhiteSpace(spatialOrigin) || !isActiveAndEnabled) return;
            spatialPoll = StartCoroutine(Catalog.Poll());
        }

        int avmProbeToken;

        void RestartAvmProbe()
        {
            avmProbeToken++;
            if (avmProbe != null) { StopCoroutine(avmProbe); avmProbe = null; }
            if (string.IsNullOrWhiteSpace(avmOrigin) || !isActiveAndEnabled) return;
            int token = avmProbeToken;
            avmProbe = StartCoroutine(RunAvmProbe(token, 0f));
        }

        internal void EnsureAvmRecoveryProbe()
        {
            if (avmProbe == null && !string.IsNullOrWhiteSpace(avmOrigin) && isActiveAndEnabled)
            {
                int token = ++avmProbeToken;
                avmProbe = StartCoroutine(RunAvmProbe(token, .75f));
            }
        }

        IEnumerator RunAvmProbe(int token, float initialDelaySeconds)
        {
            try
            {
                yield return Catalog.ProbeAvmLoop(initialDelaySeconds);
            }
            finally
            {
                if (avmProbeToken == token)
                    avmProbe = null;
            }
        }

        public event Action ConnectionsChanged;
        internal void RetryService(bool spatial)
        {
            if (spatial) RestartSpatialPoll();
            else RestartAvmProbe();
        }
        public event Action<bool, bool> ServiceConnectionsChanged;

        public IEnumerator WatchSpatialCache(Models.Feed feed, Func<bool> current, Action<string> changed)
        {
            if (feed == null || string.IsNullOrEmpty(feed.uuid) || !feed.uuid.StartsWith("spatial:", StringComparison.Ordinal))
                yield break;
            string id = feed.uuid.Substring("spatial:".Length);
            string path = "/api/spatial/items/" + Uri.EscapeDataString(id) + "/status";
            int consecutiveFailures = 0;
            while (current() && !feed.seekable && !string.IsNullOrWhiteSpace(spatialOrigin))
            {
                yield return new WaitForSecondsRealtime(2);
                if (!current() || string.IsNullOrWhiteSpace(spatialOrigin)) yield break;
                bool failed = false;
                bool pollOk = false;
                yield return ReadJson(spatialOrigin, path, false, null, (json, ok) =>
                {
                    if (!ok || json == null) return;
                    pollOk = true;
                    var row = json["item"] as JObject ?? json;
                    if (!current() || (string)row["id"] != id) return;
                    string state = (string)row["status"];
                    failed = state == "error";
                    feed.seekable |= state == "ready_full" || (bool?)row["seekable"] == true;
                    feed.cacheProgress = CacheProgress(row);
                    float duration = (float?)row["duration_seconds"] ?? 0;
                    if (duration > 0) feed.duration = duration;
                    changed(failed ? "空间视频缓存失败" : null);
                });
                if (failed) yield break;
                if (pollOk) consecutiveFailures = 0;
                else if (++consecutiveFailures >= 3) yield break;
            }
        }

        static float CacheProgress(JObject row) => Mathf.Clamp01((float?)row["progress"] ?? (float?)row["cache_progress"] ?? 0f);

        static string MediaUrl(string origin, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Uri.TryCreate(origin, UriKind.Absolute, out var root)) return "";
            if (!Uri.TryCreate(root, path, out var resolved) || (resolved.Scheme != "http" && resolved.Scheme != "https")) return "";
            return resolved.AbsoluteUri;
        }

        static string AvmError(long code, string fallback) => code == 401 || code == 403 ? "AVM 片匣需要有效的访问令牌，请检查连接设置" : fallback;

        IEnumerator ReadJson(string origin, string path, bool avm, string body, Action<JObject, bool> done, Action<long> status = null)
        {
            string url = MediaUrl(origin, path);
            if (url.Length == 0) { done(null, false); yield break; }
            using (var req = UnityWebRequest.Get(url))
            {
                if (body != null)
                {
                    req.method = "POST";
                    req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
                    req.SetRequestHeader("Content-Type", "application/json");
                }
                string token = Connections.TokenForRequest(avmOrigin, url);
                if (token.Length > 0)
                {
                    req.redirectLimit = 0;
                    req.SetRequestHeader("X-Access-Token", token);
                }
                req.timeout = 8;
#if ABPLAYER_FIELD_DEBUG
                double startedAt = Time.realtimeSinceStartupAsDouble;
#endif
                yield return req.SendWebRequest();
                status?.Invoke(req.responseCode);
                JObject json = null;
                string raw = req.downloadHandler?.text;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    try { json = JObject.Parse(raw); }
                    catch (JsonException) { }
                }
                bool ok = req.result == UnityWebRequest.Result.Success && json != null;
#if ABPLAYER_FIELD_DEBUG
                FieldDebug.FieldDebugRecorder.RecordHttp(
                    avm || (!string.IsNullOrEmpty(avmOrigin) && url.StartsWith(avmOrigin, StringComparison.OrdinalIgnoreCase)),
                    req.method, path, req.responseCode,
                    (long)Math.Round((Time.realtimeSinceStartupAsDouble - startedAt) * 1000d),
                    req.result == UnityWebRequest.Result.Success, req.error);
#endif
                done(json, ok);
            }
        }

        public static string NormalizeStereo(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "sbs": case "lr": case "side_by_side": case "side-by-side": return "sbs";
                case "tb": case "ou": case "top_bottom": case "top-bottom": return "tb";
                default: return "mono";
            }
        }

        public sealed class AvmPlayback
        {
            public sealed class Part
            {
                public int Id;
                public string Url;
                public string Filename;
                public string ScrubUrl;
                public string PreviewUrl;
                public string CompatStatusUrl;
                public bool CompatReady;
                public double DurationSeconds;
                public string MimeType;
                public string CompatMode;
                public string CompatReason;
                public bool IsHdr;
                public long BitrateBps;
            }
            public readonly List<Part> Parts = new List<Part>();
            public string StateUrl;
            public string VersionKey;
            public string LibraryId;
            public string FolderId;
            public string Error;
            public long HttpStatus;
            public string Filename;
            public bool IsVr;
            public bool HasVrFlag;
            public int Index;
            public double ResumeSeconds;
            public bool SessionClosed;
            public Part CurrentPart => Index >= 0 && Index < Parts.Count ? Parts[Index] : null;
            public int CurrentFileId => CurrentPart?.Id ?? 0;
            public string CurrentFilename => !string.IsNullOrWhiteSpace(CurrentPart?.Filename)
                ? CurrentPart.Filename : (Filename ?? "");
        }

        public IEnumerator ResolvePlayback(Models.Feed feed, Action<AvmPlayback> done, double? startAt = null, bool populateSiblingParts = true)
        {
            long status = 0;
            var payload = new JObject { ["player"] = "internal" };
            if (feed.requestedPart > 0) payload["file_id"] = feed.requestedPart;
            if (startAt.HasValue) payload["start_at"] = Math.Max(0d, startAt.Value);
            AvmPlayback plan = null;
            bool serverProvidedFiles = false;
            bool primaryOk = false;
            bool pcFile = feed.catalogMedia?.IsPcFile == true;
            var playbackPath = pcFile ? "/api/quest/folder-playback/" + feed.catalogMedia.FileId :
                "/api/quest/playback/" + feed.avmMovieId;
            yield return ReadJson(avmOrigin, playbackPath, true, payload.ToString(Formatting.None), (json, ok) =>
            {
                primaryOk = ok;
                if (!ok)
                {
                    if (pcFile && status == 404)
                    {
                        plan = new AvmPlayback { Error = "该视频已取消共享或不存在", HttpStatus = status };
                        return;
                    }
                    string serverDetail = ((string)json?["detail"] ?? (string)json?["error"] ?? "").Trim();
                    string fallback = !string.IsNullOrEmpty(serverDetail)
                        ? serverDetail
                        : (status == 404 ? "AVM 片匣找不到可播放的文件" : (pcFile ? "PC 文件夹播放请求失败" : "AVM 片匣播放请求失败"));
                    plan = new AvmPlayback { Error = AvmError(status, fallback), HttpStatus = status };
                    return;
                }
                plan = new AvmPlayback
                {
                    StateUrl = MediaUrl(avmOrigin, (string)json["state_path"]),
                    VersionKey = (string)json["version_key"],
                    LibraryId = (string)json["library_id"],
                    FolderId = (string)json["folder_id"] ?? "",
                    ResumeSeconds = Math.Max(0, (double?)json["position"] ?? 0),
                    Filename = (string)json["filename"] ?? "",
                    HasVrFlag = json["vr"] != null,
                    IsVr = CatalogMedia.Flag(json["vr"])
                };
                if (json["files"] is JArray files && files.Count > 0)
                {
                    serverProvidedFiles = true;
                    foreach (var item in files.OfType<JObject>())
                        plan.Parts.Add(new AvmPlayback.Part
                        {
                            Id = (int?)item["file_id"] ?? (int?)item["id"] ?? 0,
                            Url = MediaUrl(avmOrigin, (string)item["media_path"]),
                            Filename = (string)item["filename"] ?? "",
                            PreviewUrl = MediaUrl(avmOrigin, (string)item["preview_path"]),
                            CompatStatusUrl = MediaUrl(avmOrigin, (string)item["compat_status_path"]),
                            CompatReady = CatalogMedia.Flag(item["compat_ready"]),
                            DurationSeconds = Math.Max(0d, (double?)item["duration"] ?? 0d),
                            MimeType = (string)item["mime_type"] ?? "",
                            CompatMode = (string)item["compat_mode"] ?? "",
                            CompatReason = (string)item["compat_reason"] ?? "",
                            IsHdr = CatalogMedia.Flag(item["hdr"]),
                            BitrateBps = Math.Max(0L, (long?)item["bitrate_bps"] ?? 0L)
                        });
                }
                if (plan.Parts.Count == 0)
                    plan.Parts.Add(new AvmPlayback.Part
                    {
                        Id = (int?)json["file_id"] ?? 0,
                        Url = MediaUrl(avmOrigin, (string)json["media_path"]),
                        Filename = plan.Filename,
                        PreviewUrl = MediaUrl(avmOrigin, (string)json["preview_path"]),
                        CompatStatusUrl = MediaUrl(avmOrigin, (string)json["compat_status_path"]),
                        CompatReady = CatalogMedia.Flag(json["compat_ready"]),
                        DurationSeconds = Math.Max(0d, (double?)json["duration"] ?? 0d),
                        MimeType = (string)json["mime_type"] ?? "",
                        CompatMode = (string)json["compat_mode"] ?? "",
                        CompatReason = (string)json["compat_reason"] ?? "",
                        IsHdr = CatalogMedia.Flag(json["hdr"]),
                        BitrateBps = Math.Max(0L, (long?)json["bitrate_bps"] ?? 0L)
                    });
                if (CatalogMedia.Flag(json["scrub_preview"]) && Uri.TryCreate(avmOrigin, UriKind.Absolute, out var origin))
                    foreach (var part in plan.Parts)
                    {
                        string candidate = !string.IsNullOrWhiteSpace(part.PreviewUrl)
                            ? part.PreviewUrl
                            : BuildCompatSafePreviewUrl(part.Url);
                        if (Uri.TryCreate(candidate, UriKind.Absolute, out var media) &&
                            ConnectionSettingsStore.SameMediaOrigin(origin, media) &&
                            media.AbsolutePath.StartsWith("/api/quest/media/", StringComparison.Ordinal) &&
                            media.AbsolutePath.EndsWith("/preview.jpg", StringComparison.Ordinal) &&
                            media.Query.Length == 0 && media.Fragment.Length == 0)
                            part.ScrubUrl = candidate;
                    }
                plan.Index = (int?)json["start_index"] ?? 0;
                if (!string.IsNullOrEmpty(feed.catalogMedia?.LibraryId) && feed.catalogMedia.LibraryId != plan.LibraryId)
                    plan.Error = pcFile ? "电脑连接已切换，请刷新 PC 文件夹再播放" : "AVM 片匣已切换，请刷新后再播放";
                else if (plan.CurrentPart == null || plan.CurrentFileId <= 0 ||
                    string.IsNullOrWhiteSpace(plan.CurrentPart.Url) ||
                    (feed.requestedPart > 0 && plan.CurrentFileId != feed.requestedPart))
                    plan.Error = pcFile ? "PC 文件夹返回的播放文件与所选文件不符" : "AVM 片匣返回的播放文件与所选分段不符";
            }, code => status = code);
            Catalog.ReportAvmRequestResult(primaryOk || status == 409, status);

            // Legacy servers only. A ticket with files is authoritative, even for one file.
            if (!pcFile && populateSiblingParts && plan != null && string.IsNullOrEmpty(plan.Error) &&
                !serverProvidedFiles && plan.Parts.Count == 1 && feed.avmMovieId > 0)
            {
                var current = plan.Parts[0];
                bool detailOk = false;
                long detailCode = 0;
                yield return ReadJson(avmOrigin, "/api/movies/" + feed.avmMovieId, true, null, (detail, ok) =>
                {
                    detailOk = ok;
                    if (!ok || !(detail?["files"] is JArray detailFiles) || detailFiles.Count < 2) return;
                    var entries = CatalogDetailDrawer.SelectPlayablePartEntries(detailFiles, current.Id);
                    if (entries.Length < 2) return;
                    int matchIdx = Array.FindIndex(entries, e => e.id == current.Id);
                    if (matchIdx < 0) return;
                    plan.Parts.Clear();
                    for (int i = 0; i < entries.Length; i++)
                    {
                        var e = entries[i];
                        bool isCurrent = e.id == current.Id;
                        plan.Parts.Add(new AvmPlayback.Part
                        {
                            Id = e.id,
                            Url = isCurrent ? current.Url : "",
                            Filename = !string.IsNullOrWhiteSpace(e.filename) ? e.filename : (isCurrent ? current.Filename : "")
                        });
                    }
                    plan.Index = matchIdx;
                }, code => detailCode = code);
                Catalog.ReportAvmRequestResult(detailOk, detailCode);
            }

            done(plan ?? new AvmPlayback { Error = pcFile ? "PC 文件夹播放请求失败" : "AVM 片匣播放请求失败" });
        }

        public IEnumerator ReadAvmCompatStatus(string statusUrl, Action<JObject, bool> done)
        {
            if (string.IsNullOrWhiteSpace(statusUrl) ||
                !Uri.TryCreate(avmOrigin, UriKind.Absolute, out var origin) ||
                !Uri.TryCreate(statusUrl, UriKind.Absolute, out var target) ||
                !ConnectionSettingsStore.SameMediaOrigin(origin, target) ||
                !target.AbsolutePath.StartsWith("/api/quest/media/", StringComparison.Ordinal) ||
                !target.AbsolutePath.EndsWith("/compat/status", StringComparison.Ordinal))
            {
                done?.Invoke(null, false);
                yield break;
            }
            yield return ReadJson(avmOrigin, target.AbsolutePath, true, null, (json, ok) => done?.Invoke(json, ok));
        }

        public static string BuildCompatSafePreviewUrl(string partUrl)
        {
            if (string.IsNullOrWhiteSpace(partUrl)) return "";
            const string compatSuffix = "/compat/index.m3u8";
            string baseUrl = partUrl.EndsWith(compatSuffix, StringComparison.Ordinal)
                ? partUrl.Substring(0, partUrl.Length - compatSuffix.Length)
                : partUrl;
            return baseUrl + "/preview.jpg";
        }

        public void SavePlayback(AvmPlayback plan, double position, double duration, double watched, bool ended, bool finished)
        {
            if (plan == null || plan.SessionClosed || string.IsNullOrEmpty(plan.StateUrl) || !isActiveAndEnabled) return;
            if (ended) plan.SessionClosed = true;
            var body = new JObject { ["position"] = position, ["duration"] = duration,
                ["watched_sec"] = watched, ["ended"] = ended, ["finished"] = finished,
                ["is_last_part"] = plan.Parts.Count == 0 || plan.Index >= plan.Parts.Count - 1 };
            int fileId = plan.CurrentFileId;
            if (fileId > 0) body["file_id"] = fileId;
            StartCoroutine(PostPlaybackState(plan.StateUrl, body.ToString(Formatting.None), ended));
        }

        IEnumerator PostPlaybackState(string url, string body, bool final)
        {
            bool ok = false;
            long code = 0;
            yield return ReadJson(avmOrigin, url, true, body, (_, success) => ok = success || (code >= 200 && code < 300), c => code = c);
            if (!ok && final)
            {
                code = 0;
                yield return ReadJson(avmOrigin, url, true, body, (_, success) => ok = success || (code >= 200 && code < 300), c => code = c);
            }
            if (!ok) Debug.LogWarning($"[ABPlayer] 播放进度未同步到 AVM 片匣 (HTTP {code})");
        }

        CoverTextureCache textures;
        internal CoverTextureCache Covers => textures ??= new CoverTextureCache(this);
        public void BindCover(RawImage target, string url, Texture2D placeholder) => Covers.Bind(target, url, placeholder);
        void OnApplicationPause(bool paused)
        {
            if (externalSources == null) return;
            if (paused) externalSources.TrimLocalProviderMemory();
            else
            {
                externalSources.RefreshLocalProviders(notify: true);
                OnExternalFocusReturned();
            }
        }

        void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus) return;
            externalSources?.RefreshLocalProviders(notify: true);
            OnExternalFocusReturned();
        }

        void OnExternalFocusReturned()
        {
#if ABPLAYER_PICO && !UNITY_EDITOR
            // A 2D login window can return XR input without an Android resume.
            if (!OVRManager.hasInputFocus) return;
            externalSources?.RecheckLocalBindingOnNextRequest();
#endif
            CatalogHomeView.Instance?.OnExternalAppResumed();
        }

        void OnDestroy()
        {
#if ABPLAYER_PICO && !UNITY_EDITOR
            OVRManager.InputFocusAcquired -= OnExternalFocusReturned;
#endif
            externalSources?.UnbindActiveLocal();
#if ABPLAYER_PICO
            smbServers?.DisposeNativeConnections();
#endif
            if (ReferenceEquals(PlaybackSourceResolverRegistry.Current, repository))
                PlaybackSourceResolverRegistry.Current = null;
            textures?.Clear();
        }
    }
}
