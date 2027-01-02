using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

namespace ABPlayer
{
    public sealed class CoverTextureCache
    {
        const int Limit = 180;
        const long MaxBytes = 112L * 1024L * 1024L;
        const int MaxConcurrentLoads = 6;
        const int AndroidCoverMaxEdge = 384;
        const float FailureRetryDelaySeconds = 60f;
        readonly NetworkManager network;
        readonly Dictionary<string, Texture2D> textures = new();
        readonly Dictionary<string, long> textureBytes = new();
        readonly Dictionary<string, LinkedListNode<string>> order = new();
        readonly LinkedList<string> recent = new();
        readonly Dictionary<RawImage, PendingLoad> targets = new();
        readonly Dictionary<RawImage, Texture2D> placeholders = new();
        readonly struct PendingLoad
        {
            public readonly string CacheUrl;
            public readonly string RawUrl;
            public readonly CatalogMedia Cloud;
#if ABPLAYER_PICO
            public bool IsAvatar => Cloud == null && CacheUrl.IndexOf(".hdslb.com/bfs/face/", System.StringComparison.OrdinalIgnoreCase) >= 0;
#endif
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            public readonly double BoundAt;
#endif
            public PendingLoad(string cacheUrl, string rawUrl, CatalogMedia cloud)
            {
                CacheUrl = cacheUrl;
                RawUrl = rawUrl;
                Cloud = cloud;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                BoundAt = Time.realtimeSinceStartupAsDouble;
#endif
            }
        }
        readonly HashSet<string> loading = new();
        readonly Queue<PendingLoad> queue = new();
#if ABPLAYER_PICO
        static BilibiliCoverStore disk;
        readonly Queue<PendingLoad> avatars = new();
        readonly List<PendingLoad> nextRow = new(5);
        int nextIndex, readyCovers;
#endif
        readonly Dictionary<string, float> failedUntil = new();
        readonly List<RawImage> deadTargets = new();
        long totalBytes;
        int generation, trimEpoch, activeLoads, bindCounter;
#if UNITY_EDITOR
        internal int ActiveLoads => activeLoads;
#endif
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
        internal int DebugQueue => queue.Count + avatars.Count;
        internal int DebugLoads => activeLoads;
        internal int DebugTextures => textures.Count;
#endif
        public int EvictionEpoch { get; private set; }

        public CoverTextureCache(NetworkManager owner) { network = owner; }

        public Texture2D Get(string url)
        {
            if (string.IsNullOrEmpty(url) || !textures.TryGetValue(url, out var image)) return null;
            if (!image)
            {
                textures.Remove(url);
                RemoveByteAccounting(url);
                if (order.TryGetValue(url, out var deadNode)) { recent.Remove(deadNode); order.Remove(url); }
                return null;
            }
            recent.Remove(order[url]);
            recent.AddFirst(order[url]);
            return image;
        }

        public void Unbind(RawImage target)
        {
            if (target != null)
            {
                targets.Remove(target);
                placeholders.Remove(target);
            }
        }

        internal void UnbindTree(Transform root)
        {
            if (!root) return;
            deadTargets.Clear();
            foreach (var pair in targets)
                if (!pair.Key || pair.Key.transform.IsChildOf(root)) deadTargets.Add(pair.Key);
            foreach (var target in deadTargets)
            {
                if (target) target.texture = null;
                targets.Remove(target);
                placeholders.Remove(target);
            }
            deadTargets.Clear();
        }

        internal bool HasDemand(string url)
        {
            foreach (var pair in targets)
                if (pair.Value.CacheUrl == url && pair.Key && pair.Key.isActiveAndEnabled) return true;
#if ABPLAYER_PICO
            foreach (var item in nextRow)
                if (item.CacheUrl == url) return true;
#endif
            return false;
        }

#if ABPLAYER_PICO
        internal void CancelPrefetch()
        {
            nextRow.Clear();
            nextIndex = 0;
        }

        internal void PrefetchRow(List<CatalogMedia> items, int start, int columns)
        {
            CancelPrefetch();
            if (items == null || !Application.isPlaying) return;
            for (int i = start; i < items.Count && i < start + columns; i++)
            {
                var media = items[i];
                if (media?.Source != "bilibili" || media.Group != null) continue;
                string raw = BilibiliClient.NormalizeImageUrl(media.Cover);
                string key = ResizeBilibiliThumbnailUrl(raw);
                if (!BilibiliCoverStore.Eligible(key) || textures.ContainsKey(key)) continue;
                nextRow.Add(new PendingLoad(key, raw, null));
            }
            PumpQueue();
        }
#endif

        void Enqueue(PendingLoad item)
        {
#if ABPLAYER_PICO
            if (item.IsAvatar)
            {
                avatars.Enqueue(item);
                return;
            }
#endif
            queue.Enqueue(item);
        }

        void ClearQueue()
        {
            queue.Clear();
#if ABPLAYER_PICO
            avatars.Clear();
            readyCovers = 0;
            CancelPrefetch();
#endif
        }

        static bool IsBilibiliImageHost(string url)
        {
            if (!System.Uri.TryCreate(url, System.UriKind.Absolute, out var uri)) return false;
            string host = (uri.Host ?? "").ToLowerInvariant();
            return host == "hdslb.com" || host.EndsWith(".hdslb.com", System.StringComparison.Ordinal) ||
                   host == "bilibili.com" || host.EndsWith(".bilibili.com", System.StringComparison.Ordinal);
        }

        static long EstimateTextureBytes(Texture2D tex)
        {
            if (!tex) return 0L;
            int bpp = tex.format switch
            {
                TextureFormat.RGB24 => 3,
                TextureFormat.RGB565 => 2,
                TextureFormat.Alpha8 => 1,
                TextureFormat.R8 => 1,
                _ => 4
            };
            long baseBytes = (long)Mathf.Max(1, tex.width) * Mathf.Max(1, tex.height) * bpp;
            return tex.mipmapCount > 1 ? (baseBytes * 4L + 2L) / 3L : baseBytes;
        }

        void SetByteAccounting(string url, long bytes)
        {
            if (textureBytes.TryGetValue(url, out long prev)) totalBytes -= prev;
            textureBytes[url] = bytes;
            totalBytes += bytes;
            if (totalBytes < 0L) totalBytes = 0L;
        }

        void RemoveByteAccounting(string url)
        {
            if (textureBytes.TryGetValue(url, out long prev))
            {
                totalBytes -= prev;
                textureBytes.Remove(url);
                if (totalBytes < 0L) totalBytes = 0L;
            }
        }

        internal static string ResizeBilibiliThumbnailUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || url.IndexOf('@') >= 0 || url.IndexOf('?') >= 0 || url.IndexOf('#') >= 0)
                return url;
            if (!System.Uri.TryCreate(url, System.UriKind.Absolute, out var uri)) return url;
            string host = (uri.Host ?? "").ToLowerInvariant();
            if (host == "music.126.net" || host.EndsWith(".music.126.net", System.StringComparison.Ordinal))
            {
                string mPath = uri.AbsolutePath ?? "";
                int mDot = mPath.LastIndexOf('.');
                if (mDot > 0 && mDot < mPath.Length - 1)
                {
                    string mExt = mPath.Substring(mDot).ToLowerInvariant();
                    if (mExt == ".jpg" || mExt == ".jpeg" || mExt == ".png" || mExt == ".webp")
                        return url + "?param=" + AndroidCoverMaxEdge + "y" + AndroidCoverMaxEdge;
                }
                return url;
            }
            if (host != "hdslb.com" && !host.EndsWith(".hdslb.com", System.StringComparison.Ordinal))
                return url;
            string path = uri.AbsolutePath ?? "";
            if (!path.StartsWith("/bfs/", System.StringComparison.OrdinalIgnoreCase)) return url;
            int dot = path.LastIndexOf('.');
            if (dot < 0 || dot >= path.Length - 1) return url;
            string ext = path.Substring(dot).ToLowerInvariant();
            if (ext != ".jpg" && ext != ".jpeg" && ext != ".png") return url;
#if ABPLAYER_PICO
            const int coverWidth = 960;
#else
            const int coverWidth = 672;
#endif
            int width = path.IndexOf("/bfs/face/", System.StringComparison.OrdinalIgnoreCase) >= 0 ? 160 : coverWidth;
            string outExt = ext == ".png" ? ".png" : ".jpg";
            return url + "@" + width + "w" + outExt;
        }

        public void Bind(RawImage target, string url, Texture2D placeholder, CatalogMedia cloud = null)
        {
            if (!target) return;
            string rawUrl = BilibiliClient.NormalizeImageUrl(url);
            string cacheUrl = ResizeBilibiliThumbnailUrl(rawUrl);
            if (++bindCounter >= 32 || targets.Count > 128)
            {
                bindCounter = 0;
                PruneDeadTargets();
            }
            string fallback = cacheUrl != rawUrl ? rawUrl : null;
            if (cloud != null)
            {
                // Same URL can represent different media under different WebDAV accounts.
                cacheUrl = cloud.CloudAuthVersion == network.CloudDrives.AuthVersion
                    ? $"{cloud.Uri}|{cloud.CloudAuthVersion}|{cloud.FileBytes}|{cloud.Cover}|{cloud.CloudPoster}" : "";
                fallback = cloud.CloudPoster;
            }
            var pending = new PendingLoad(cacheUrl ?? "", fallback, cloud);
            targets[target] = pending;
            if (placeholder) placeholders[target] = placeholder;
            else placeholders.Remove(target);
            var image = Get(cacheUrl);
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            if (image) FieldDebug.PicoFieldTrace.Current?.CoverMemoryHit();
#endif
            Set(target, image ? image : placeholder ? placeholder : Texture2D.grayTexture);
            if (!image && !string.IsNullOrEmpty(cacheUrl) && Application.isPlaying && network && network.isActiveAndEnabled)
            {
                if (failedUntil.TryGetValue(cacheUrl, out float retryAt) && Time.unscaledTime < retryAt) return;
                if (loading.Add(cacheUrl))
                {
                    Enqueue(pending);
                    PumpQueue();
                }
            }
        }

        void PruneDeadTargets()
        {
            deadTargets.Clear();
            foreach (var pair in targets)
                if (!pair.Key) deadTargets.Add(pair.Key);
            for (int i = 0; i < deadTargets.Count; i++)
            {
                targets.Remove(deadTargets[i]);
                placeholders.Remove(deadTargets[i]);
            }
            deadTargets.Clear();
        }

        void RestorePlaceholder(RawImage target)
        {
            if (!target) return;
            placeholders.TryGetValue(target, out var ph);
            Set(target, ph ? ph : Texture2D.grayTexture);
        }

        int pacedGeneration = -1, lastTextureFrame = -1;
        static bool Scrolling
        {
            get
            {
#if ABPLAYER_PICO
                var home = CatalogHomeView.Instance;
                return home && home.Grid && home.Grid.PaceCovers;
#else
                return false;
#endif
            }
        }

        bool CanStart => activeLoads < MaxConcurrentLoads && (queue.Count > 0
#if ABPLAYER_PICO
            || avatars.Count > 0 || (nextIndex < nextRow.Count && activeLoads < 2)
#endif
        );

        // Recycled cards or freshly opened playlists can request dozens of covers in one layout pass.
        // Pace request dispatch smoothly across frames so main-thread UI and VR frame times stay flat.
        IEnumerator PumpPaced(int version)
        {
            try
            {
                while (CanStart)
                {
                    yield return null;
                    if (generation != version || !network || !network.isActiveAndEnabled) yield break;
#if ABPLAYER_PICO
                    StartQueued(Scrolling ? 1 : 2);
#else
                    StartQueued(3);
#endif
                }
            }
            finally
            {
                if (pacedGeneration == version) pacedGeneration = -1;
            }
        }

        void PumpQueue()
        {
            if (!network || !network.isActiveAndEnabled || !CanStart || pacedGeneration == generation) return;
            // Bind runs once per card. Wait for the whole layout pass before spending a frame's budget.
            pacedGeneration = generation;
            network.StartCoroutine(PumpPaced(generation));
        }

        void StartQueued(int budget)
        {
            while (budget > 0 && CanStart)
            {
                PendingLoad item;
#if ABPLAYER_PICO
                bool speculative = queue.Count == 0 && avatars.Count == 0;
                if (speculative)
                {
                    // Reserve the URL only at dispatch so a real bind always goes first.
                    item = nextRow[nextIndex++];
                    if (textures.ContainsKey(item.CacheUrl) ||
                        (failedUntil.TryGetValue(item.CacheUrl, out float retry) && Time.unscaledTime < retry) ||
                        !loading.Add(item.CacheUrl)) continue;
                }
                else item = (queue.Count > 0 ? queue : avatars).Dequeue();
#else
                const bool speculative = false;
                item = queue.Dequeue();
#endif
                string nextUrl = item.CacheUrl;
                // A queued URL may outlive its drawer, filter or recycled card. Other visible
                // consumers can still share the download; otherwise release the dedup slot.
                if (string.IsNullOrEmpty(nextUrl) || textures.ContainsKey(nextUrl) || !HasDemand(nextUrl))
                {
                    loading.Remove(nextUrl);
                    continue;
                }
                activeLoads++;
                budget--;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                FieldDebug.PicoFieldTrace.Current?.CoverStart(speculative);
#endif
                network.StartCoroutine(Load(item, generation, trimEpoch, speculative));
            }
        }

        internal static float LastFrameCoverUploadMs;
        internal static int LastFrameCoverUploadId;
        internal static int LastFrameCoverFallbackCount;

        static void RecordCoverUploadMs(long startTicks, bool usedFallback)
        {
            float ms = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            if (LastFrameCoverUploadId != Time.frameCount)
            {
                LastFrameCoverUploadId = Time.frameCount;
                LastFrameCoverUploadMs = 0f;
                LastFrameCoverFallbackCount = 0;
            }
            LastFrameCoverUploadMs += ms;
            if (usedFallback) LastFrameCoverFallbackCount++;
        }

        static void Set(RawImage target, Texture texture)
        {
            if (ReferenceEquals(target.texture, texture)) return;
            target.texture = texture;
            if (target.TryGetComponent<AspectRatioFitter>(out var fit) && texture && texture.height > 0)
                fit.aspectRatio = (float)texture.width / texture.height;
            if (target.TryGetComponent<AutoRawImageCropper>(out var autoCrop)) autoCrop.UpdateCrop();
            if (target.TryGetComponent<RoundedCoverCropper>(out var roundCrop)) roundCrop.Sync();
        }

        bool CloudAuthorization(CatalogMedia media, string url, out string authorization)
        {
            authorization = "";
            if (media.CloudAuthVersion != network.CloudDrives.AuthVersion ||
                !RemoteMediaRules.TryParseCloudItemUri(media.Uri, out string driveId, out _)) return false;
            var drive = network.CloudDrives.FindById(driveId);
            if (drive == null) return false;
            if (drive.Kind != RemoteMediaRules.KindWebDav) return true;
            if (!RemoteMediaRules.MatchesBaseUrlPrefix(drive.BaseUrl, url)) return false;
            if (drive.AuthMode == RemoteMediaRules.AuthBasic &&
                (!string.IsNullOrEmpty(drive.Username) || !string.IsNullOrEmpty(drive.Secret)))
                authorization = CloudDriveRules.BuildBasicAuthHeader(drive.Username, drive.Secret);
            return true;
        }

        static UnityWebRequest TextureRequest(string url)
        {
            var options = DownloadedTextureParams.Default;
            options.readable = false; options.mipmapChain = true;
            return UnityWebRequestTexture.GetTexture(url, options);
        }

        UnityWebRequest CreateRequest(string url, CatalogMedia cloud, bool includeBiliReferer, bool rawBytes, out bool isBiliImage)
        {
            var request = rawBytes ? UnityWebRequest.Get(url) : TextureRequest(url);
            try
            {
                string token = cloud == null ? network.Connections.TokenForRequest(network.avmOrigin, url) : "";
                isBiliImage = false;
                if (cloud != null)
                {
                    // Server-provided thumbs can point at an unrelated service. Never borrow its token.
                    if (!CloudAuthorization(cloud, url, out var auth)) throw new System.InvalidOperationException();
                    request.redirectLimit = auth.Length > 0 ? 0 : 2;
                    if (auth.Length > 0) request.SetRequestHeader("Authorization", auth);
                }
                else if (TryApplyRemoteMediaImageAuth(url, request))
                {
                }
                else if (token.Length > 0)
                {
                    request.redirectLimit = 0;
                    request.SetRequestHeader("X-Access-Token", token);
                }
                else if (network.ExternalSources.TryGetImageRequestAuth(url, out string extHdr, out string extVal, out bool isExt) || isExt)
                {
                    request.redirectLimit = 0;
                    request.SetRequestHeader("Accept", "image/jpeg, image/png, image/webp");
                    if (extHdr.Length > 0 && extVal.Length > 0)
                        request.SetRequestHeader(extHdr, extVal);
                }
                else if (IsBilibiliImageHost(url))
                {
                    isBiliImage = true;
                    request.SetRequestHeader("User-Agent", BilibiliClient.DefaultUserAgent);
                    if (includeBiliReferer)
                        request.SetRequestHeader("Referer", "https://www.bilibili.com/");
                }
                request.timeout = cloud == null ? 10 : 5;
                return request;
            }
            catch
            {
                request.Dispose();
                throw;
            }
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        // Must resolve via AndroidJavaClass on the Unity main thread so Unity uses the app
        // ClassLoader (raw AndroidJNI.FindClass uses BootClassLoader even on UnityMain and
        // returns null for app classes like com.abplayer.xr.LoungeMedia!).
        static AndroidJavaClass loungeMediaClass;
        static System.IntPtr loungeMediaClassGlobal = System.IntPtr.Zero;
        static System.IntPtr decodeRgbaMethodId = System.IntPtr.Zero;
        static bool androidDecodeInitAttempted;
        static bool loggedOffThreadFailure;
        static AndroidJavaClass deviceMedia;
        static System.Threading.Tasks.Task<sbyte[]> activeProbe;
        static bool probeClaimed;
        static int probeId;

        static sbyte[] DecodeRemote(int id, string url, string authorization)
        {
            if (AndroidJNI.AttachCurrentThread() != 0) return null;
            try
            {
                return deviceMedia.CallStatic<sbyte[]>("decodeRemoteThumbnailRgba", id, url, authorization, AndroidCoverMaxEdge);
            }
            catch (System.Exception) { return null; }
            finally { AndroidJNI.DetachCurrentThread(); }
        }

        static Texture2D UploadRgba(sbyte[] decoded, int w, int h)
        {
            Texture2D image = null;
            try
            {
                image = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false, linear: false);
                image.SetPixelData(decoded, 0, 8);
                image.Apply(false, true);
                return image;
            }
            catch (System.Exception)
            {
                if (image) Object.Destroy(image);
                return null;
            }
        }

        IEnumerator ProbeVideo(PendingLoad item, int version, System.Action<Texture2D> finish)
        {
            var cloud = item.Cloud;
            if (!RemoteMediaRules.TryParseCloudItemUri(cloud.Uri, out string drive, out _)) yield break;
            string scope = $"no-range:{drive}:{cloud.CloudAuthVersion}";
            bool Needed() => version == generation && cloud.CloudAuthVersion == network.CloudDrives.AuthVersion &&
                HasDemand(item.CacheUrl);
            float settled = Time.unscaledTime + .2f;
            while (Needed())
            {
                if (failedUntil.TryGetValue(scope, out float retry) && retry > Time.unscaledTime) yield break;
                if (Scrolling) settled = Time.unscaledTime + .2f;
                if (Time.unscaledTime >= settled && !probeClaimed && (activeProbe == null || activeProbe.IsCompleted)) break;
                yield return null;
            }
            if (!Needed() || !CloudAuthorization(cloud, cloud.CloudVideoUrl, out string auth)) yield break;
            try { deviceMedia ??= new AndroidJavaClass("com.abplayer.xr.DeviceMediaBridge"); }
            catch (System.Exception) { yield break; }
            int id = ++probeId;
            string video = cloud.CloudVideoUrl;
            var task = activeProbe = System.Threading.Tasks.Task.Run(() => DecodeRemote(id, video, auth));
            probeClaimed = true;
            try
            {
                while (!task.IsCompleted && Needed()) yield return null;
                if (!Needed() || task.IsFaulted || task.IsCanceled) yield break;
                var packet = task.Result;
                if (packet != null && packet.Length == 0)
                    failedUntil[scope] = Time.unscaledTime + FailureRetryDelaySeconds;
                if (!LoungeRules.TryParseRawRgbaHeader(packet, AndroidCoverMaxEdge, out int w, out int h)) yield break;
                while (Needed() && (Scrolling || lastTextureFrame == Time.frameCount)) yield return null;
                if (!Needed()) yield break;
                lastTextureFrame = Time.frameCount;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                finish(UploadRgba(packet, w, h));
                RecordCoverUploadMs(start, false);
            }
            finally
            {
                probeClaimed = false;
                if (!task.IsCompleted)
                {
                    try { deviceMedia.CallStatic("cancelRemoteThumbnail", id); }
                    catch (System.Exception) { }
                }
                else if (activeProbe == task) activeProbe = null;
            }
        }

        internal static bool TryGetLoungeMediaDecodeRgba(out System.IntPtr cls, out System.IntPtr mid)
        {
            EnsureAndroidDecodeRefsOnMainThread();
            cls = loungeMediaClassGlobal;
            mid = decodeRgbaMethodId;
            return cls != System.IntPtr.Zero && mid != System.IntPtr.Zero;
        }

        static void EnsureAndroidDecodeRefsOnMainThread()
        {
            if (androidDecodeInitAttempted) return;
            androidDecodeInitAttempted = true;
            try
            {
                loungeMediaClass = new AndroidJavaClass("com.abplayer.xr.LoungeMedia");
                System.IntPtr rawCls = loungeMediaClass.GetRawClass();
                if (rawCls == System.IntPtr.Zero)
                {
                    Debug.LogWarning("[CoverCache] AndroidJavaClass(LoungeMedia).GetRawClass() returned null");
                    return;
                }
                System.IntPtr mid = AndroidJNI.GetStaticMethodID(rawCls, "decodeRgba", "([BII)[B");
                System.IntPtr exc = AndroidJNI.ExceptionOccurred();
                if (exc != System.IntPtr.Zero)
                {
                    AndroidJNI.ExceptionClear();
                    AndroidJNI.DeleteLocalRef(exc);
                    Debug.LogWarning("[CoverCache] GetStaticMethodID(decodeRgba) threw JNI exception");
                    return;
                }
                if (mid == System.IntPtr.Zero)
                {
                    Debug.LogWarning("[CoverCache] GetStaticMethodID(decodeRgba) returned null");
                    return;
                }
                loungeMediaClassGlobal = rawCls;
                decodeRgbaMethodId = mid;
                Debug.Log("[CoverCache] Off-thread LoungeMedia.decodeRgba ready (AndroidJavaClass)");
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[CoverCache] Failed to cache LoungeMedia.decodeRgba JNI refs: " + ex.Message);
            }
        }

#endif

        IEnumerator Load(PendingLoad pending, int version, int loadTrimEpoch, bool speculative)
        {
            string url = pending.CacheUrl;
            string rawFallbackUrl = pending.RawUrl;
            var cloud = pending.Cloud;
            Texture2D image = null;
            bool ok = false;
            bool canceledRetry = false;
            string requestUrl = cloud == null ? url : cloud.Cover;
            bool includeReferer = false;
            bool triedRawFallback = false;
            bool triedReferer = false;
            bool unityFallback = false;
            bool releasedSlot = false;
#if ABPLAYER_PICO
            bool checkedDisk = false;
#endif
            try
            {
                for (int attempt = 0; attempt < 3 && !string.IsNullOrEmpty(requestUrl); attempt++)
                {
#if UNITY_ANDROID && !UNITY_EDITOR
                    bool useOffThreadDecode = !unityFallback && !IsBilibiliImageHost(requestUrl);
                    if (useOffThreadDecode && !TryGetLoungeMediaDecodeRgba(out _, out _))
                    {
                        unityFallback = true;
                        useOffThreadDecode = false;
                    }
#else
                    bool useOffThreadDecode = false;
#endif
                    UnityWebRequest request;
                    bool isBiliImage;
                    try
                    {
                        request = CreateRequest(requestUrl, cloud, includeBiliReferer: includeReferer, rawBytes: useOffThreadDecode, out isBiliImage);
                    }
                    catch (System.Exception)
                    {
                        break;
                    }

                    long responseCode = 0;
                    byte[] rawData = null;
#if ABPLAYER_PICO
                    bool fromDisk = false;
#endif
                    try
                    {
#if ABPLAYER_PICO
                        // Check only after CreateRequest has ruled out authenticated origins.
                        if (isBiliImage && !checkedDisk && BilibiliCoverStore.Eligible(url))
                        {
                            checkedDisk = true;
                            disk ??= new BilibiliCoverStore(Application.temporaryCachePath);
                            while (!disk.Indexed.IsCompleted) yield return null;
                            if (version != generation || !HasDemand(url)) { canceledRetry = true; break; }
                            string cached = disk.Lookup(url);
                            if (cached != null)
                            {
                                request.Dispose();
                                request = TextureRequest(cached);
                                fromDisk = true;
                            }
                        }
#if ABPLAYER_FIELD_DEBUG
                        if (!fromDisk && isBiliImage) FieldDebug.PicoFieldTrace.Current?.CoverWeb();
#endif
#endif
                        var operation = request.SendWebRequest();
                        if (cloud == null) yield return operation;
                        else while (!operation.isDone)
                        {
                            if (version != generation || !HasDemand(url) || cloud.CloudAuthVersion != network.CloudDrives.AuthVersion)
                            {
                                canceledRetry = true;
                                request.Abort();
                                break;
                            }
                            if (request.downloadedBytes > 8 * 1024 * 1024) { request.Abort(); break; }
                            yield return null;
                        }
                        if (canceledRetry) break;
                        responseCode = request.responseCode;
                        if (version == generation && request.result == UnityWebRequest.Result.Success)
                        {
                            if (!HasDemand(url)) { canceledRetry = true; break; }
                            if (useOffThreadDecode)
                            {
                                rawData = request.downloadHandler?.data;
                            }
                            else
                            {
                                // A completed cover must not wait behind a burst of ready avatars.
#if ABPLAYER_PICO
                                bool urgent = isBiliImage && !pending.IsAvatar && !speculative;
                                if (urgent) readyCovers++;
                                while (version == generation && (lastTextureFrame == Time.frameCount ||
                                    (isBiliImage && !urgent && readyCovers > 0)))
                                    yield return null;
                                if (urgent && version == generation) readyCovers--;
#else
                                while (version == generation && lastTextureFrame == Time.frameCount)
                                    yield return null;
#endif
                                if (version != generation) break;
                                if (!HasDemand(url)) { canceledRetry = true; break; }
                                lastTextureFrame = Time.frameCount;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                                var trace = FieldDebug.PicoFieldTrace.Current;
                                double traceStart = trace != null ? Time.realtimeSinceStartupAsDouble : 0;
#endif
                                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                                image = DownloadHandlerTexture.GetContent(request);
                                ok = image != null;
                                RecordCoverUploadMs(start, unityFallback);
#if ABPLAYER_PICO
                                if (ok && checkedDisk && !fromDisk && isBiliImage && request.url == url &&
                                    request.downloadedBytes <= BilibiliCoverStore.MaxImageBytes &&
                                    BilibiliCoverStore.Cacheable(request.GetResponseHeader("Cache-Control")))
                                    _ = disk.Save(url, request.downloadHandler.data);
#endif
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                                if (ok) trace?.CoverReady(traceStart, image.width, image.height);
                                if (ok && fromDisk) trace?.CoverDiskHit();
#endif
                            }
                        }
                    }
                    finally
                    {
                        request.Dispose();
                    }

#if ABPLAYER_PICO
                    // Android can evict cached files independently. Preserve all network retries.
                    if (fromDisk && !ok) { attempt--; continue; }
#endif
#if UNITY_ANDROID && !UNITY_EDITOR
                    if (useOffThreadDecode && rawData != null && rawData.Length > 0 && version == generation)
                    {
                        sbyte[] decoded = null;
                        yield return LoungeIO.Run(
                            () => LoungeTextures.DecodeRgbaOnWorker(rawData, AndroidCoverMaxEdge, AndroidCoverMaxEdge, loungeMediaClassGlobal, decodeRgbaMethodId),
                            (packet, _) => decoded = packet);
                        if (version != generation) break;
                        if (!HasDemand(url)) { canceledRetry = true; break; }

                        if (LoungeRules.TryParseRawRgbaHeader(decoded, AndroidCoverMaxEdge, out int w, out int h))
                        {
                            while (version == generation && lastTextureFrame == Time.frameCount)
                                yield return null;
                            if (version != generation) break;
                            if (!HasDemand(url)) { canceledRetry = true; break; }
                            lastTextureFrame = Time.frameCount;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                            var trace = FieldDebug.PicoFieldTrace.Current;
                            double traceStart = trace != null ? Time.realtimeSinceStartupAsDouble : 0;
#endif
                            long start = System.Diagnostics.Stopwatch.GetTimestamp();
                            image = UploadRgba(decoded, w, h);
                            ok = image != null;
                            RecordCoverUploadMs(start, false);
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                            if (ok) trace?.CoverReady(traceStart, image.width, image.height);
#endif
                        }
                        if (!ok)
                        {
                            // Retry via Unity's threaded texture decoder. LoadImage blocks the XR thread.
                            unityFallback = true;
                            if (!loggedOffThreadFailure)
                            {
                                loggedOffThreadFailure = true;
                                Debug.LogWarning("[CoverCache] Retrying cover via DownloadHandlerTexture");
                            }
                            continue;
                        }
                    }
#endif

                    if (ok || version != generation)
                        break;
                    if ((cloud != null || responseCode == 400 || responseCode == 404) && !triedRawFallback &&
                        !string.IsNullOrEmpty(rawFallbackUrl) && rawFallbackUrl != requestUrl)
                    {
                        if (!HasDemand(url)) { canceledRetry = true; break; }
                        triedRawFallback = true;
                        requestUrl = rawFallbackUrl;
                        continue;
                    }
                    if (!isBiliImage)
                        break;
                    if (responseCode == 403 && !triedReferer)
                    {
                        if (!HasDemand(url)) { canceledRetry = true; break; }
                        triedReferer = true;
                        includeReferer = true;
                        continue;
                    }
                    break;
                }
#if UNITY_ANDROID && !UNITY_EDITOR
                if (!ok && !canceledRetry && version == generation && !string.IsNullOrEmpty(cloud?.CloudVideoUrl))
                {
                    // A slow keyframe must never occupy the image queue or block an available poster.
                    releasedSlot = true;
                    activeLoads = Mathf.Max(0, activeLoads - 1);
                    PumpQueue();
                    yield return ProbeVideo(pending, version, tex => image = tex);
                    ok = image != null;
                    canceledRetry = !HasDemand(url);
                }
#endif
            }
            finally
            {
                if (version == generation)
                {
                    if (!releasedSlot) activeLoads = Mathf.Max(0, activeLoads - 1);
                    loading.Remove(url);
                }
            }

            if (version != generation || (cloud != null && cloud.CloudAuthVersion != network.CloudDrives.AuthVersion))
            {
                if (image) Object.Destroy(image);
                PumpQueue();
                yield break;
            }

            if (!ok)
            {
                if (!canceledRetry)
                {
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                    FieldDebug.PicoFieldTrace.Current?.CoverFailed();
#endif
                    if (!speculative) failedUntil[url] = Time.unscaledTime + FailureRetryDelaySeconds;
                }
                PumpQueue();
                yield break;
            }

            if (loadTrimEpoch != trimEpoch && !HasDemand(url))
            {
                Object.Destroy(image);
                PumpQueue();
                yield break;
            }

            failedUntil.Remove(url);
            image.filterMode = FilterMode.Trilinear; image.wrapMode = TextureWrapMode.Clamp;
            Texture2D overwrittenTex = null;
            if (textures.TryGetValue(url, out var existingTex) && existingTex != image)
                overwrittenTex = existingTex;
            textures[url] = image;
            SetByteAccounting(url, EstimateTextureBytes(image));
            if (order.TryGetValue(url, out var existingNode))
                recent.Remove(existingNode);
            order[url] = recent.AddFirst(url);
            deadTargets.Clear();
            foreach (var binding in targets)
            {
                if (!binding.Key) deadTargets.Add(binding.Key);
                else if (binding.Value.CacheUrl == url)
                {
                    Set(binding.Key, image);
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                    if (image.width >= 400) FieldDebug.PicoFieldTrace.Current?.CoverShown(binding.Value.BoundAt);
#endif
                }
            }
            for (int i = 0; i < deadTargets.Count; i++)
            {
                targets.Remove(deadTargets[i]);
                placeholders.Remove(deadTargets[i]);
            }
            deadTargets.Clear();
            if (overwrittenTex) Object.Destroy(overwrittenTex);

            bool evictedAny = false;
            for (var node = recent.Last; node != null && (textures.Count > Limit || totalBytes > MaxBytes);)
            {
                var older = node.Previous;
                string candidateUrl = node.Value;
                if (!HasDemand(candidateUrl))
                {
                    var evictedTex = textures[candidateUrl];
                    foreach (var pair in targets)
                        if (pair.Key && pair.Value.CacheUrl == candidateUrl && pair.Key.texture == evictedTex)
                            RestorePlaceholder(pair.Key);
                    Object.Destroy(evictedTex);
                    textures.Remove(candidateUrl);
                    RemoveByteAccounting(candidateUrl);
                    order.Remove(candidateUrl);
                    recent.Remove(node);
                    evictedAny = true;
                }
                node = older;
            }
            if (evictedAny) EvictionEpoch++;
            PumpQueue();
        }

        public void TrimUnused()
        {
#if ABPLAYER_PICO
            CancelPrefetch();
#endif
            trimEpoch++;
            PruneDeadTargets();
            bool evictedAny = false;
            for (var node = recent.Last; node != null;)
            {
                var older = node.Previous;
                string candidateUrl = node.Value;
                if (!HasDemand(candidateUrl))
                {
                    if (textures.TryGetValue(candidateUrl, out var evictedTex))
                    {
                        foreach (var pair in targets)
                            if (pair.Key && pair.Value.CacheUrl == candidateUrl && pair.Key.texture == evictedTex)
                                RestorePlaceholder(pair.Key);
                        if (evictedTex) Object.Destroy(evictedTex);
                        textures.Remove(candidateUrl);
                    }
                    RemoveByteAccounting(candidateUrl);
                    order.Remove(candidateUrl);
                    recent.Remove(node);
                    evictedAny = true;
                }
                node = older;
            }
            if (evictedAny) EvictionEpoch++;
        }

        public void ClearForOrigin(string origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return;
            string prefix = origin.Trim().TrimEnd('/');
            // Bump generation so any in-flight loads from the cleared origin are discarded on completion.
            generation++;
            activeLoads = 0;
            loading.Clear();
            ClearQueue();

            var toRemove = textures.Keys.Where(u => MatchesOriginPrefix(prefix, u)).ToList();
            for (int i = 0; i < toRemove.Count; i++)
            {
                string url = toRemove[i];
                var tex = textures[url];
                foreach (var pair in targets)
                    if (pair.Key && pair.Value.CacheUrl == url && pair.Key.texture == tex)
                        RestorePlaceholder(pair.Key);
                if (tex) Object.Destroy(tex);
                textures.Remove(url);
                RemoveByteAccounting(url);
                if (order.TryGetValue(url, out var node)) { recent.Remove(node); order.Remove(url); }
            }
            var failedKeys = failedUntil.Keys.Where(u => MatchesOriginPrefix(prefix, u)).ToList();
            for (int i = 0; i < failedKeys.Count; i++) failedUntil.Remove(failedKeys[i]);
            EvictionEpoch++;

            // Re-enqueue still-bound targets whose in-flight requests were superseded by generation++,
            // including same-origin covers when the cleared origin is still configured (e.g. token rotation).
            PruneDeadTargets();
            if (Application.isPlaying && network && network.isActiveAndEnabled)
            {
                bool originStillActive =
                    (!string.IsNullOrWhiteSpace(network.avmOrigin) &&
                     string.Equals(network.avmOrigin.Trim().TrimEnd('/'), prefix, System.StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(network.spatialOrigin) &&
                     string.Equals(network.spatialOrigin.Trim().TrimEnd('/'), prefix, System.StringComparison.OrdinalIgnoreCase)) ||
                    IsRemotePrefixActive(prefix);
                foreach (var pair in targets)
                {
                    string u = pair.Value.CacheUrl;
                    if (!pair.Key || string.IsNullOrEmpty(u)) continue;
                    if (!originStillActive && MatchesOriginPrefix(prefix, u)) continue;
                    if (textures.ContainsKey(u)) continue;
                    if (failedUntil.TryGetValue(u, out float retryAt) && Time.unscaledTime < retryAt) continue;
                    if (loading.Add(u)) Enqueue(pair.Value);
                }
                PumpQueue();
            }
        }

        static bool MatchesOriginPrefix(string prefix, string url)
        {
            if (RemoteMediaRules.TryNormalizeBaseUrl(prefix, out _))
                return RemoteMediaRules.MatchesBaseUrlPrefix(prefix, url);
            return url.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase) &&
                   (url.Length == prefix.Length || url[prefix.Length] == '/' || url[prefix.Length] == '?');
        }

        bool IsRemotePrefixActive(string prefix)
        {
            if (!RemoteMediaRules.TryNormalizeBaseUrl(prefix, out string norm)) return false;
            var emby = network.EmbyServers?.Servers;
            if (emby != null)
                for (int i = 0; i < emby.Count; i++)
                    if (string.Equals(emby[i].BaseUrl, norm, System.StringComparison.Ordinal)) return true;
            var cloud = network.CloudDrives?.Drives;
            if (cloud != null)
                for (int i = 0; i < cloud.Count; i++)
                    if (string.Equals(cloud[i].BaseUrl, norm, System.StringComparison.Ordinal)) return true;
            return false;
        }

        bool TryApplyRemoteMediaImageAuth(string url, UnityWebRequest request)
        {
            var embyMatch = network.EmbyServers != null
                ? RemoteMediaRules.SelectBestPrefixMatch(network.EmbyServers.Servers, s => s.Id, s => s.BaseUrl, network.EmbyServers.ActiveServerId, url)
                : null;
            var cloudMatch = network.CloudDrives != null
                ? RemoteMediaRules.SelectBestPrefixMatch(network.CloudDrives.Drives, d => d.Id, d => d.BaseUrl, network.CloudDrives.ActiveDriveId, url)
                : null;
            if (embyMatch == null && cloudMatch == null) return false;
            int eLen = embyMatch?.BaseUrl?.Length ?? -1;
            int cLen = cloudMatch?.BaseUrl?.Length ?? -1;
            request.redirectLimit = 0;
            request.SetRequestHeader("Accept", "image/jpeg, image/png");
            if (eLen >= cLen)
            {
                if (network.EmbyClient != null && network.EmbyClient.TryGetImageRequestAuth(url, out string eHdr, out string eVal, out _) &&
                    !string.IsNullOrEmpty(eHdr) && !string.IsNullOrEmpty(eVal))
                    request.SetRequestHeader(eHdr, eVal);
            }
            else if (network.CloudClient != null && network.CloudClient.TryGetImageRequestAuth(url, out string cHdr, out string cVal, out _) &&
                     !string.IsNullOrEmpty(cHdr) && !string.IsNullOrEmpty(cVal))
            {
                request.SetRequestHeader(cHdr, cVal);
            }
            return true;
        }

        public void Clear()
        {
            generation++;
            EvictionEpoch++;
            activeLoads = 0;
            foreach (var pair in targets)
                if (pair.Key) RestorePlaceholder(pair.Key);
            foreach (var texture in textures.Values) if (texture) Object.Destroy(texture);
            textures.Clear(); textureBytes.Clear(); totalBytes = 0L; order.Clear(); recent.Clear(); loading.Clear(); ClearQueue(); failedUntil.Clear(); targets.Clear(); placeholders.Clear();
        }
    }
}
