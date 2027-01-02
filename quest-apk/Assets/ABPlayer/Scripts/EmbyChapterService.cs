using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Runtime service for Emby / Jellyfin chapters and seek-preview thumbnails
    /// (Jellyfin Trickplay tile sheets -> Emby .bif index -> Chapter image fallback)
    /// with auth/version-scoped bounded LRU caches, pre-decode image header guards,
    /// bounded concurrent texture fetches, coroutine generation isolation, and
    /// deterministic Texture2D teardown.
    /// </summary>
    public sealed class EmbyChapterService : MonoBehaviour
    {
        public const int MaxCachedItems = 16;
        public const int MaxCachedTextures = 24;
        public const long MaxTextureCacheBytes = 24L * 1024L * 1024L;
        public const int MaxCachedBifFiles = 4;
        public const long MaxTotalBifCacheBytes = 24L * 1024L * 1024L;
        public const int MaxSingleBifBytes = 12 * 1024 * 1024;
        public const int MaxImageDownloadBytes = 4 * 1024 * 1024;
        public const int MaxDecodedTextureDimension = EmbyChapterRules.MaxDecodedTextureDimension;
        public const long MaxDecodedTexturePixels = EmbyChapterRules.MaxDecodedTexturePixels;
        public const int MaxConcurrentTextureFetches = 3;
        public const int MaxQueuedTextureFetches = 6;
        public const int PreferredPreviewWidth = 320;
        const int FetchTimeoutSeconds = 10;
        const double MetadataRetryCooldownSec = 15.0;
        const double BifRetryCooldownSec = 30.0;
        const double FailedTextureCooldownSec = 30.0;

        static readonly Rect FullUvRect = new Rect(0f, 0f, 1f, 1f);

        public static EmbyChapterService Instance { get; private set; }
        public event Action<string> ChaptersLoaded;

        sealed class ItemEntry
        {
            public string ScopedKey = "";
            public string CanonicalMediaKey = "";
            public string ServerScope = "";
            public string ServerId = "";
            public string ItemId = "";
            public string MediaSourceId = "";
            public bool MetadataFetched;
            public bool MetadataFetching;
            public double NextMetadataRetryAt;
            public bool BifFetched;
            public bool BifFetching;
            public bool BifUnavailable;
            public double NextBifRetryAt;
            public List<EmbyChapterInfo> Chapters = new List<EmbyChapterInfo>();
            public EmbyTrickplayInfo Trickplay;
            public BifIndex Bif;
            public readonly List<Action> PendingMetadataCallbacks = new List<Action>();
            public readonly List<Action> PendingBifCallbacks = new List<Action>();
        }

        sealed class PendingTextureRequest
        {
            public readonly EmbyServerEntry Server;
            public readonly string CacheKey;
            public readonly string Url;
            public readonly int Generation;
            public readonly int AuthVersion;

            public PendingTextureRequest(EmbyServerEntry server, string cacheKey, string url, int generation, int authVersion)
            {
                Server = server;
                CacheKey = cacheKey;
                Url = url;
                Generation = generation;
                AuthVersion = authVersion;
            }
        }

        BoundedLruCache<string, ItemEntry> itemCache;
        BoundedLruCache<string, byte[]> bifBytesCache;
        BoundedLruCache<string, Texture2D> textureCache;
        readonly Dictionary<string, List<Action>> inFlightTextures = new Dictionary<string, List<Action>>(StringComparer.Ordinal);
        readonly LinkedList<PendingTextureRequest> queuedTextureFetches = new LinkedList<PendingTextureRequest>();
        readonly Dictionary<string, double> failedTextureRetryAt = new Dictionary<string, double>(StringComparer.Ordinal);
        MyVulkanSurfacePlugin boundPlugin;
        int cacheGeneration;
        int activeTextureFetches;
        int lastObservedAuthVersion = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoBootstrap()
        {
            EnsureInstance();
        }

        public static EmbyChapterService EnsureInstance()
        {
            if (Instance) return Instance;
            var existing = UnityEngine.Object.FindFirstObjectByType<EmbyChapterService>(FindObjectsInactive.Include);
            if (existing)
            {
                Instance = existing;
                existing.EnsureCaches();
                return existing;
            }
            var host = new GameObject("EmbyChapterService") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(host);
            Instance = host.AddComponent<EmbyChapterService>();
            Instance.EnsureCaches();
            return Instance;
        }

        void Awake()
        {
            if (Instance && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            EnsureCaches();
        }

        void OnEnable()
        {
            PlaybackControlsController.RegisterPreviewProvider(ResolveSeekPreview);
        }

        void OnDisable()
        {
            PlaybackControlsController.UnregisterPreviewProvider(ResolveSeekPreview);
        }

        void Update()
        {
            if (boundPlugin) return;
            var plugin = MyVulkanSurfacePlugin.Instance;
            if (!plugin) return;
            boundPlugin = plugin;
            boundPlugin.PlaybackRequested += OnPlaybackRequested;
        }

        void OnDestroy()
        {
            PlaybackControlsController.UnregisterPreviewProvider(ResolveSeekPreview);
            if (boundPlugin)
            {
                boundPlugin.PlaybackRequested -= OnPlaybackRequested;
                boundPlugin = null;
            }
            StopAllCoroutines();
            ClearCache();
            if (Instance == this) Instance = null;
        }

        bool ResolveSeekPreview(string mediaKey, long targetMs, out SeekPreviewRichInfo info)
        {
            info = default;
            string lookupKey = mediaKey ?? "";
            var desc = boundPlugin ? boundPlugin.ActiveDescriptor : null;
            if (desc != null &&
                string.Equals(desc.Source, RemoteMediaRules.EmbySourceId, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(desc.EmbyServerId) &&
                !string.IsNullOrEmpty(desc.EmbyItemId))
            {
                lookupKey = RemoteMediaRules.BuildEmbyItemUri(desc.EmbyServerId, desc.EmbyItemId);
            }
            if (string.IsNullOrEmpty(lookupKey)) return false;

            bool hasChapter = TryFindChapterAt(lookupKey, targetMs, out EmbyChapterInfo chapter);
            string capturedMediaKey = mediaKey ?? "";
            long capturedTargetMs = targetMs;
            bool hasThumb = TryGetPreviewThumbnail(
                lookupKey,
                targetMs,
                out Texture2D tex,
                out Rect uvRect,
                onLoaded: () => PlaybackControlsController.Instance?.RefreshActiveSeekPreviewIfMatching(capturedMediaKey, capturedTargetMs));

            if (!hasChapter && !hasThumb) return false;

            info = new SeekPreviewRichInfo(
                hasChapter ? chapter.Name : "",
                hasThumb ? tex : null,
                hasThumb ? uvRect : new Rect(0f, 0f, 1f, 1f),
                hasChapter ? chapter.StartPositionMs : 0L,
                hasChapter ? chapter.EndPositionMs : 0L,
                hasChapter ? chapter.ImageIndex : -1);
            return true;
        }

        void EnsureCaches()
        {
            if (itemCache == null)
            {
                itemCache = new BoundedLruCache<string, ItemEntry>(
                    MaxCachedItems,
                    comparer: StringComparer.Ordinal,
                    onEvict: OnItemEvicted);
            }
            if (bifBytesCache == null)
            {
                bifBytesCache = new BoundedLruCache<string, byte[]>(
                    MaxCachedBifFiles,
                    MaxTotalBifCacheBytes,
                    StringComparer.Ordinal);
            }
            if (textureCache == null)
            {
                textureCache = new BoundedLruCache<string, Texture2D>(
                    MaxCachedTextures,
                    MaxTextureCacheBytes,
                    StringComparer.Ordinal,
                    onEvict: DestroyEvictedTexture);
            }
        }

        void SyncAuthGeneration(EmbyClient emby)
        {
            if (emby == null) return;
            int authVer = emby.AuthVersion;
            if (lastObservedAuthVersion >= 0 && lastObservedAuthVersion != authVer)
            {
                ClearCache();
            }
            lastObservedAuthVersion = authVer;
        }

        void OnItemEvicted(string key, ItemEntry entry)
        {
            bifBytesCache?.Remove(key);
            if (entry == null) return;
            entry.Bif = null;
            entry.PendingMetadataCallbacks.Clear();
            entry.PendingBifCallbacks.Clear();
        }

        static void DestroyEvictedTexture(string key, Texture2D tex)
        {
            if (tex) UnityEngine.Object.Destroy(tex);
        }

        static long EstimateTextureBytes(Texture2D tex)
        {
            if (!tex) return 0L;
            long pixels = (long)Math.Max(1, tex.width) * Math.Max(1, tex.height);
            return pixels * 4L;
        }

        bool IsTextureOnCooldown(string key, double now)
        {
            if (!failedTextureRetryAt.TryGetValue(key, out double retryAt))
                return false;
            if (now >= retryAt)
            {
                failedTextureRetryAt.Remove(key);
                return false;
            }
            return true;
        }

        void MarkTextureFailed(string key)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (failedTextureRetryAt.Count >= 256)
            {
                var expired = new List<string>();
                foreach (var kv in failedTextureRetryAt)
                {
                    if (now >= kv.Value) expired.Add(kv.Key);
                }
                for (int i = 0; i < expired.Count; i++) failedTextureRetryAt.Remove(expired[i]);
                if (failedTextureRetryAt.Count >= 256) failedTextureRetryAt.Clear();
            }
            failedTextureRetryAt[key] = now + FailedTextureCooldownSec;
        }

        void OnPlaybackRequested(string contentId, string sessionId)
        {
            var desc = boundPlugin ? boundPlugin.ActiveDescriptor : null;
            if (desc == null || !string.Equals(desc.Source, RemoteMediaRules.EmbySourceId, StringComparison.Ordinal))
                return;
            if (string.IsNullOrEmpty(desc.EmbyServerId) || string.IsNullOrEmpty(desc.EmbyItemId))
                return;
            string mediaKey = RemoteMediaRules.BuildEmbyItemUri(desc.EmbyServerId, desc.EmbyItemId);
            PrefetchItem(mediaKey, desc.EmbyMediaSourceId);
        }

        static string BuildScopedItemKey(string serverScope, string itemId, string mediaSourceId)
        {
            string ms = (mediaSourceId ?? "").Trim();
            return $"{serverScope}|{itemId}|{ms}";
        }

        bool TryResolveScopedContext(
            string mediaKey,
            string explicitMediaSourceId,
            out EmbyClient emby,
            out EmbyServerEntry server,
            out string itemId,
            out string serverScope,
            out string mediaSourceId,
            out string scopedKey,
            out string canonicalMediaKey)
        {
            emby = PlayerApp.GetNetworkManager()?.EmbyClient;
            server = null;
            itemId = "";
            serverScope = "";
            mediaSourceId = "";
            scopedKey = "";
            canonicalMediaKey = "";

            // Always sync auth version BEFORE early-returning on missing/revoked server
            // so revoked credentials immediately purge cached chapters, BIFs, and textures.
            SyncAuthGeneration(emby);

            if (emby == null || !emby.TryResolveServerAndItem(mediaKey, out server, out itemId))
                return false;

            serverScope = emby.GetServerCacheScope(server);
            mediaSourceId = !string.IsNullOrWhiteSpace(explicitMediaSourceId)
                ? explicitMediaSourceId.Trim()
                : ResolveActiveMediaSourceId(server.Id, itemId);
            canonicalMediaKey = RemoteMediaRules.BuildEmbyItemUri(server.Id, itemId);
            scopedKey = BuildScopedItemKey(serverScope, itemId, mediaSourceId);
            return true;
        }

        ItemEntry GetOrCreateEntry(
            string scopedKey,
            string canonicalMediaKey,
            string serverScope,
            string serverId,
            string itemId,
            string mediaSourceId)
        {
            EnsureCaches();
            if (itemCache.TryGet(scopedKey, out var entry) && entry != null)
                return entry;
            entry = new ItemEntry
            {
                ScopedKey = scopedKey,
                CanonicalMediaKey = canonicalMediaKey,
                ServerScope = serverScope,
                ServerId = serverId,
                ItemId = itemId,
                MediaSourceId = mediaSourceId ?? ""
            };
            itemCache.Set(scopedKey, entry);
            return entry;
        }

        bool IsCurrentLiveEntry(ItemEntry entry, int generation, int authVersion, EmbyClient emby)
        {
            if (entry == null || generation != cacheGeneration || emby == null || emby.AuthVersion != authVersion)
                return false;
            return itemCache != null && itemCache.TryPeek(entry.ScopedKey, out var current) && ReferenceEquals(current, entry);
        }

        public void ClearCache()
        {
            cacheGeneration++;
            queuedTextureFetches.Clear();
            inFlightTextures.Clear();
            failedTextureRetryAt.Clear();
            itemCache?.Clear();
            bifBytesCache?.Clear();
            textureCache?.Clear();
        }

        public void PrefetchItem(string mediaKey, string mediaSourceId = "", Action onChaptersReady = null)
        {
            if (!TryResolveScopedContext(
                mediaKey, mediaSourceId,
                out var emby, out var server, out string itemId,
                out string serverScope, out string resolvedSourceId, out string scopedKey, out string canonicalMediaKey))
                return;

            var entry = GetOrCreateEntry(scopedKey, canonicalMediaKey, serverScope, server.Id, itemId, resolvedSourceId);
            if (entry.MetadataFetched)
            {
                onChaptersReady?.Invoke();
                return;
            }
            // Explicit open/prefetch bypasses transient failure cooldown so retrying an item immediately re-fetches.
            entry.NextMetadataRetryAt = 0d;
            AddBoundedCallback(entry.PendingMetadataCallbacks, onChaptersReady);
            if (!entry.MetadataFetching)
            {
                entry.MetadataFetching = true;
                StartCoroutine(FetchItemMetadataRoutine(server, entry, cacheGeneration, emby.AuthVersion));
            }
        }

        public bool TryGetChapters(string mediaKey, out IReadOnlyList<EmbyChapterInfo> chapters)
        {
            chapters = null;
            if (!TryResolveScopedContext(
                mediaKey, "",
                out var emby, out var server, out string itemId,
                out string serverScope, out string resolvedSourceId, out string scopedKey, out string canonicalMediaKey))
                return false;

            EnsureCaches();
            if (itemCache.TryGet(scopedKey, out var entry) && entry != null && entry.MetadataFetched)
            {
                chapters = entry.Chapters;
                return entry.Chapters != null && entry.Chapters.Count > 0;
            }

            entry = GetOrCreateEntry(scopedKey, canonicalMediaKey, serverScope, server.Id, itemId, resolvedSourceId);
            double now = Time.realtimeSinceStartupAsDouble;
            if (!entry.MetadataFetching && now >= entry.NextMetadataRetryAt)
            {
                entry.MetadataFetching = true;
                StartCoroutine(FetchItemMetadataRoutine(server, entry, cacheGeneration, emby.AuthVersion));
            }
            return false;
        }

        public bool TryFindChapterAt(string mediaKey, long positionMs, out EmbyChapterInfo chapter)
        {
            chapter = null;
            if (!TryGetChapters(mediaKey, out var chapters))
                return false;
            return EmbyChapterRules.TryFindChapterAt(chapters, positionMs, out chapter);
        }

        public bool TryGetPreviewThumbnail(
            string mediaKey,
            long positionMs,
            out Texture2D tex,
            out Rect uvRect,
            Action onLoaded = null)
        {
            tex = null;
            uvRect = FullUvRect;
            if (!TryResolveScopedContext(
                mediaKey, "",
                out var emby, out var server, out string itemId,
                out string serverScope, out string resolvedSourceId, out string scopedKey, out string canonicalMediaKey))
                return false;

            var entry = GetOrCreateEntry(scopedKey, canonicalMediaKey, serverScope, server.Id, itemId, resolvedSourceId);
            double now = Time.realtimeSinceStartupAsDouble;
            if (!entry.MetadataFetched)
            {
                AddBoundedCallback(entry.PendingMetadataCallbacks, onLoaded);
                if (!entry.MetadataFetching && now >= entry.NextMetadataRetryAt)
                {
                    entry.MetadataFetching = true;
                    StartCoroutine(FetchItemMetadataRoutine(server, entry, cacheGeneration, emby.AuthVersion));
                }
                return false;
            }

            long clampedMs = positionMs < 0L ? 0L : positionMs;

            // Priority 1: Jellyfin Trickplay tile sheet + exact UV rect.
            if (entry.Trickplay != null && entry.Trickplay.IsValid &&
                EmbyChapterRules.TryResolveTrickplayTile(entry.Trickplay, clampedMs, out var lookup))
            {
                string tileKey = $"tp:{entry.ScopedKey}:{entry.Trickplay.MediaSourceId}:{entry.Trickplay.Width}:{lookup.TileIndex}";
                if (textureCache.TryGet(tileKey, out var cachedTile) && cachedTile)
                {
                    tex = cachedTile;
                    uvRect = new Rect(lookup.UvX, lookup.UvY, lookup.UvWidth, lookup.UvHeight);
                    return true;
                }
                if (!IsTextureOnCooldown(tileKey, now))
                {
                    string tileUrl = EmbyRules.BuildTrickplayTileUrl(
                        server.BaseUrl,
                        entry.ItemId,
                        entry.Trickplay.Width,
                        lookup.TileIndex,
                        entry.Trickplay.MediaSourceId);
                    if (!string.IsNullOrEmpty(tileUrl))
                    {
                        RequestTextureAsync(server, tileKey, tileUrl, emby.AuthVersion, onLoaded);
                        return false;
                    }
                }
            }

            // Priority 2: Emby binary .bif index frame lookup.
            byte[] cachedBifBytes = null;
            bool hasBifData = entry.Bif != null && bifBytesCache != null &&
                bifBytesCache.TryGet(entry.ScopedKey, out cachedBifBytes) && cachedBifBytes != null;
            if (hasBifData)
            {
                if (entry.Bif.TryGetFrameAt(clampedMs, out var frame) &&
                    frame.Length > 0 &&
                    frame.Length <= EmbyChapterRules.MaxBifFrameBytes &&
                    frame.Offset >= 0 &&
                    frame.Offset + frame.Length <= cachedBifBytes.Length)
                {
                    string frameKey = $"bif:{entry.ScopedKey}:{frame.Index}";
                    if (textureCache.TryGet(frameKey, out var cachedFrame) && cachedFrame)
                    {
                        tex = cachedFrame;
                        uvRect = FullUvRect;
                        return true;
                    }
                    if (!IsTextureOnCooldown(frameKey, now))
                    {
                        var decoded = DecodeBifFrameTexture(cachedBifBytes, frame.Offset, frame.Length);
                        if (decoded)
                        {
                            long weight = EstimateTextureBytes(decoded);
                            if (textureCache.Set(frameKey, decoded, weight))
                            {
                                tex = decoded;
                                uvRect = FullUvRect;
                                return true;
                            }
                            UnityEngine.Object.Destroy(decoded);
                        }
                        MarkTextureFailed(frameKey);
                    }
                }
            }
            else if (!entry.BifUnavailable && (!entry.BifFetched || entry.Bif != null) && now >= entry.NextBifRetryAt)
            {
                AddBoundedCallback(entry.PendingBifCallbacks, onLoaded);
                if (!entry.BifFetching)
                {
                    entry.BifFetching = true;
                    StartCoroutine(FetchBifRoutine(server, entry, cacheGeneration, emby.AuthVersion));
                }
                // Fall through to chapter image if already cached so user sees immediate feedback while BIF loads.
            }

            // Priority 3: Graceful fallback to Chapter thumbnail image.
            if (entry.Chapters != null && entry.Chapters.Count > 0 &&
                EmbyChapterRules.TryFindChapterAt(entry.Chapters, clampedMs, out var chapter) &&
                chapter != null && chapter.ImageIndex >= 0)
            {
                string chapterKey = $"ch:{entry.ScopedKey}:{chapter.ImageIndex}:{chapter.ImageTag}";
                if (textureCache.TryGet(chapterKey, out var cachedChapter) && cachedChapter)
                {
                    tex = cachedChapter;
                    uvRect = FullUvRect;
                    return true;
                }
                if (!IsTextureOnCooldown(chapterKey, now))
                {
                    string chUrl = EmbyRules.BuildChapterImageUrl(
                        server.BaseUrl,
                        entry.ItemId,
                        chapter.ImageIndex,
                        chapter.ImageTag,
                        PreferredPreviewWidth);
                    if (!string.IsNullOrEmpty(chUrl))
                    {
                        RequestTextureAsync(server, chapterKey, chUrl, emby.AuthVersion, onLoaded);
                    }
                }
            }

            return false;
        }

        string ResolveActiveMediaSourceId(string serverId, string itemId)
        {
            var plugin = boundPlugin ? boundPlugin : MyVulkanSurfacePlugin.Instance;
            var desc = plugin ? plugin.ActiveDescriptor : null;
            if (desc != null &&
                string.Equals(desc.EmbyServerId, serverId, StringComparison.Ordinal) &&
                string.Equals(desc.EmbyItemId, itemId, StringComparison.Ordinal))
            {
                return desc.EmbyMediaSourceId ?? "";
            }
            return "";
        }

        IEnumerator FetchItemMetadataRoutine(EmbyServerEntry server, ItemEntry entry, int generation, int authVersion)
        {
            var emby = PlayerApp.GetNetworkManager()?.EmbyClient;
            if (emby == null || server == null)
            {
                if (IsCurrentLiveEntry(entry, generation, authVersion, emby))
                {
                    entry.MetadataFetching = false;
                    entry.NextMetadataRetryAt = Time.realtimeSinceStartupAsDouble + MetadataRetryCooldownSec;
                    FlushCallbacks(entry.PendingMetadataCallbacks);
                }
                yield break;
            }

            string rawJson = "";
            long code = 0;
            string err = "";
            yield return emby.FetchItemChaptersAndTrickplayJson(server, entry.ItemId, (j, c, e) =>
            {
                rawJson = j;
                code = c;
                err = e;
            });

            var liveEmby = PlayerApp.GetNetworkManager()?.EmbyClient;
            SyncAuthGeneration(liveEmby);
            if (!IsCurrentLiveEntry(entry, generation, authVersion, liveEmby))
                yield break;

            entry.MetadataFetching = false;

            if (string.IsNullOrEmpty(err) && code >= 200 && code < 300)
            {
                entry.MetadataFetched = true;
                entry.NextMetadataRetryAt = 0d;
                if (!string.IsNullOrEmpty(rawJson))
                {
                    entry.Chapters = EmbyChapterRules.ParseChaptersJson(rawJson);
                    if (EmbyChapterRules.TryParseTrickplayJson(
                        rawJson,
                        entry.MediaSourceId,
                        PreferredPreviewWidth,
                        out var tp))
                    {
                        entry.Trickplay = tp;
                    }
                }
                if (entry.Chapters != null && entry.Chapters.Count > 0)
                    ChaptersLoaded?.Invoke(entry.CanonicalMediaKey);
            }
            else
            {
                // Transient error: keep MetadataFetched = false so retry succeeds after cooldown or next open.
                entry.NextMetadataRetryAt = Time.realtimeSinceStartupAsDouble + MetadataRetryCooldownSec;
            }

            FlushCallbacks(entry.PendingMetadataCallbacks);
        }

        IEnumerator FetchBifRoutine(EmbyServerEntry server, ItemEntry entry, int generation, int authVersion)
        {
            var emby = PlayerApp.GetNetworkManager()?.EmbyClient;
            if (emby == null || server == null)
            {
                if (IsCurrentLiveEntry(entry, generation, authVersion, emby))
                {
                    entry.BifFetching = false;
                    entry.NextBifRetryAt = Time.realtimeSinceStartupAsDouble + BifRetryCooldownSec;
                    FlushCallbacks(entry.PendingBifCallbacks);
                }
                yield break;
            }

            string bifUrl = EmbyRules.BuildBifUrl(
                server.BaseUrl,
                entry.ItemId,
                PreferredPreviewWidth,
                entry.MediaSourceId);
            if (string.IsNullOrEmpty(bifUrl))
            {
                if (IsCurrentLiveEntry(entry, generation, authVersion, emby))
                {
                    entry.BifFetching = false;
                    entry.BifUnavailable = true;
                    FlushCallbacks(entry.PendingBifCallbacks);
                }
                yield break;
            }

            byte[] bytes = null;
            long code = 0;
            string err = "";
            yield return emby.FetchAuthorizedBytes(server, bifUrl, FetchTimeoutSeconds, MaxSingleBifBytes, (data, c, e) =>
            {
                bytes = data;
                code = c;
                err = e;
            });

            var liveEmby = PlayerApp.GetNetworkManager()?.EmbyClient;
            SyncAuthGeneration(liveEmby);
            if (!IsCurrentLiveEntry(entry, generation, authVersion, liveEmby))
                yield break;

            entry.BifFetching = false;

            if (string.IsNullOrEmpty(err) && bytes != null && EmbyChapterRules.TryParseBif(bytes, out var parsedBif))
            {
                EnsureCaches();
                if (bifBytesCache.Set(entry.ScopedKey, bytes, bytes.Length))
                {
                    entry.BifFetched = true;
                    entry.Bif = parsedBif;
                    entry.NextBifRetryAt = 0d;
                }
                else
                {
                    entry.BifUnavailable = true;
                }
            }
            else if (code == 400 || code == 404 || code == 410 || string.IsNullOrEmpty(err))
            {
                // Definitive absence or invalid BIF payload.
                entry.BifFetched = true;
                entry.BifUnavailable = true;
            }
            else
            {
                // Transient network/server failure: allow retry after cooldown.
                entry.NextBifRetryAt = Time.realtimeSinceStartupAsDouble + BifRetryCooldownSec;
            }

            FlushCallbacks(entry.PendingBifCallbacks);
        }

        void RequestTextureAsync(EmbyServerEntry server, string cacheKey, string url, int authVersion, Action onLoaded)
        {
            if (inFlightTextures.TryGetValue(cacheKey, out var waiters))
            {
                AddBoundedCallback(waiters, onLoaded);
                return;
            }
            waiters = new List<Action>(2);
            AddBoundedCallback(waiters, onLoaded);
            inFlightTextures[cacheKey] = waiters;

            if (activeTextureFetches < MaxConcurrentTextureFetches)
            {
                activeTextureFetches++;
                StartCoroutine(FetchTextureRoutine(server, cacheKey, url, cacheGeneration, authVersion));
                return;
            }

            // Concurrency cap reached: keep only the newest bounded scrub requests in queue.
            while (queuedTextureFetches.Count >= MaxQueuedTextureFetches)
            {
                var dropped = queuedTextureFetches.First.Value;
                queuedTextureFetches.RemoveFirst();
                inFlightTextures.Remove(dropped.CacheKey);
            }
            queuedTextureFetches.AddLast(new PendingTextureRequest(server, cacheKey, url, cacheGeneration, authVersion));
        }

        void PumpTextureFetchQueue()
        {
            if (!this || !gameObject || !isActiveAndEnabled) return;
            while (activeTextureFetches < MaxConcurrentTextureFetches && queuedTextureFetches.Count > 0)
            {
                // LIFO favors the latest thumbstick scrub target during rapid scrubbing.
                var next = queuedTextureFetches.Last.Value;
                queuedTextureFetches.RemoveLast();
                if (next.Generation != cacheGeneration || !inFlightTextures.ContainsKey(next.CacheKey))
                    continue;
                activeTextureFetches++;
                StartCoroutine(FetchTextureRoutine(next.Server, next.CacheKey, next.Url, next.Generation, next.AuthVersion));
            }
        }

        IEnumerator FetchTextureRoutine(EmbyServerEntry server, string cacheKey, string url, int generation, int authVersion)
        {
            Texture2D tex = null;
            string err = "";
            try
            {
                var emby = PlayerApp.GetNetworkManager()?.EmbyClient;
                if (emby != null && server != null && emby.AuthVersion == authVersion)
                {
                    yield return emby.FetchAuthorizedTexture(
                        server, url, FetchTimeoutSeconds,
                        (t, code, e) =>
                        {
                            tex = t;
                            err = e;
                        },
                        maxDownloadBytes: MaxImageDownloadBytes,
                        maxDimension: MaxDecodedTextureDimension,
                        maxPixels: MaxDecodedTexturePixels,
                        maxEstimatedBytes: MaxTextureCacheBytes);
                }

                var liveEmby = PlayerApp.GetNetworkManager()?.EmbyClient;
                SyncAuthGeneration(liveEmby);
                if (generation != cacheGeneration || liveEmby == null || liveEmby.AuthVersion != authVersion)
                {
                    if (tex) UnityEngine.Object.Destroy(tex);
                    yield break;
                }

                inFlightTextures.TryGetValue(cacheKey, out var waiters);
                inFlightTextures.Remove(cacheKey);

                if (tex && string.IsNullOrEmpty(err))
                {
                    EnsureCaches();
                    long weight = EstimateTextureBytes(tex);
                    if (!textureCache.Set(cacheKey, tex, weight))
                    {
                        UnityEngine.Object.Destroy(tex);
                        MarkTextureFailed(cacheKey);
                    }
                    else
                    {
                        failedTextureRetryAt.Remove(cacheKey);
                    }
                }
                else
                {
                    if (tex) UnityEngine.Object.Destroy(tex);
                    MarkTextureFailed(cacheKey);
                }

                FlushCallbacks(waiters);
            }
            finally
            {
                if (activeTextureFetches > 0) activeTextureFetches--;
                PumpTextureFetchQueue();
            }
        }

        static Texture2D DecodeBifFrameTexture(byte[] bifBytes, int offset, int length)
        {
            if (bifBytes == null || offset < 0 || length <= 0 ||
                length > EmbyChapterRules.MaxBifFrameBytes ||
                offset + length > bifBytes.Length)
                return null;

            // Pre-decode header dimension guard BEFORE copying slice or allocating Texture2D.
            if (!EmbyChapterRules.ValidateImageBytesForDecode(
                bifBytes, offset, length,
                MaxDecodedTextureDimension, MaxDecodedTexturePixels, MaxTextureCacheBytes,
                out _, out _))
                return null;

            var slice = new byte[length];
            Buffer.BlockCopy(bifBytes, offset, slice, 0, length);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false);
            try
            {
                if (!ImageConversion.LoadImage(tex, slice, markNonReadable: true))
                {
                    UnityEngine.Object.Destroy(tex);
                    return null;
                }
                long actualPixels = (long)tex.width * tex.height;
                if (tex.width <= 0 || tex.height <= 0 ||
                    tex.width > MaxDecodedTextureDimension || tex.height > MaxDecodedTextureDimension ||
                    actualPixels > MaxDecodedTexturePixels || actualPixels * 4L > MaxTextureCacheBytes)
                {
                    UnityEngine.Object.Destroy(tex);
                    return null;
                }
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                return tex;
            }
            catch (Exception)
            {
                UnityEngine.Object.Destroy(tex);
                return null;
            }
        }

        static void AddBoundedCallback(List<Action> list, Action callback)
        {
            if (list == null || callback == null || list.Count >= 16) return;
            if (!list.Contains(callback)) list.Add(callback);
        }

        static void FlushCallbacks(List<Action> list)
        {
            if (list == null || list.Count == 0) return;
            var copy = list.ToArray();
            list.Clear();
            for (int i = 0; i < copy.Length; i++)
            {
                try { copy[i]?.Invoke(); }
                catch (Exception) { }
            }
        }
    }
}
