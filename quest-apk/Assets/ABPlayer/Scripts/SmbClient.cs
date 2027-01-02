using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    public sealed class SmbDiscoveredServer
    {
        public string Host = "";
        public int Port = SmbRules.DefaultPort;
        public string Name = "";
        public string Tag = "";
    }

    public sealed class SmbBrowseResult
    {
        public readonly List<CatalogMedia> Items = new();
        public readonly List<CatalogMedia> DirectoryVideos = new();
        public int Page = 1;
        public int Total;
        public int TotalPages = 1;
        public bool HasPrevious;
        public bool HasNext;
        public bool Truncated;
        public string Error = "";
    }

    /// <summary>
    /// Unity coroutine facade over SmbBridge (Java SMB2/SMB3 engine) for LAN discovery,
    /// server probing, share/directory browsing, thumbnail decoding, and playback resolution.
    /// </summary>
    internal sealed class SmbClient
    {
        sealed class CachedListing
        {
            public int AuthVersion;
            public float CachedAt;
            public bool Truncated;
            public List<SmbDirectoryItem> Entries;
            public Dictionary<string, string> PosterByStem;
            public Dictionary<string, List<string>> SubsByStem;
        }

        readonly SmbStore store;
        readonly Dictionary<string, CachedListing> cache = new(StringComparer.Ordinal);
        readonly Dictionary<string, List<string>> siblingSubtitles = new(StringComparer.Ordinal);
        const float CacheTtlSeconds = 30f;
        long activeDiscoveryReqId;

        internal SmbClient(SmbStore store)
        {
            this.store = store;
        }

        public void ClearTransientCaches()
        {
            cache.Clear();
            siblingSubtitles.Clear();
        }

        public void CancelActiveDiscovery()
        {
            long reqId = activeDiscoveryReqId;
            activeDiscoveryReqId = 0L;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            if (reqId > 0L) CancelAndroidRequest(reqId);
#endif
        }

        public IEnumerator DiscoverLan(Action<List<SmbDiscoveredServer>, string> done, Func<bool> canceled = null)
        {
            var found = new List<SmbDiscoveredServer>();
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            CancelActiveDiscovery();
            long reqId = StartAndroidDiscoverLan();
            if (reqId <= 0)
            {
                done?.Invoke(found, "无法启动局域网 SMB 扫描");
                yield break;
            }
            activeDiscoveryReqId = reqId;
            string raw = null;
            yield return PollAndroidJson(reqId, canceled, r => raw = r);
            if (activeDiscoveryReqId == reqId) activeDiscoveryReqId = 0L;
            if (canceled != null && canceled()) yield break;
            if (string.IsNullOrEmpty(raw))
            {
                done?.Invoke(found, "局域网扫描未返回结果");
                yield break;
            }
            try
            {
                var obj = JObject.Parse(raw);
                if (obj["ok"]?.Value<bool>() != true)
                {
                    done?.Invoke(found, (string)obj["error"] ?? "局域网扫描失败");
                    yield break;
                }
                if (obj["servers"] is JArray arr)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        var row = arr[i] as JObject;
                        if (row == null) continue;
                        string host = ((string)row["host"] ?? "").Trim();
                        int port = (int?)row["port"] ?? SmbRules.DefaultPort;
                        if (!SmbRules.TryNormalizeHost(host, out string cleanHost)) continue;
                        if (!SmbRules.TryNormalizePort(port, out int cleanPort)) cleanPort = SmbRules.DefaultPort;
                        found.Add(new SmbDiscoveredServer
                        {
                            Host = cleanHost,
                            Port = cleanPort,
                            Name = ((string)row["name"] ?? cleanHost).Trim(),
                            Tag = ((string)row["tag"] ?? "").Trim()
                        });
                    }
                }
                done?.Invoke(found, "");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbClient] DiscoverLan parse error: " + ex.GetType().Name);
                done?.Invoke(found, "解析扫描结果失败");
            }
#else
            yield return null;
            done?.Invoke(found, "桌面预览模式不支持真机局域网扫描，请直接手动添加服务器");
#endif
        }

        public IEnumerator Probe(SmbServerEntry draft, string password, Action<bool, string> done, Func<bool> canceled = null)
        {
            if (!SmbStore.ValidateAndNormalize(draft, password, out var clean, out string valErr))
            {
                done?.Invoke(false, valErr);
                yield break;
            }
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            long reqId = StartAndroidProbe(clean, password ?? "");
            if (reqId <= 0)
            {
                done?.Invoke(false, "无法启动 SMB 连接测试");
                yield break;
            }
            string raw = null;
            yield return PollAndroidJson(reqId, canceled, r => raw = r);
            if (canceled != null && canceled()) yield break;
            if (string.IsNullOrEmpty(raw))
            {
                done?.Invoke(false, "SMB 连接测试无响应");
                yield break;
            }
            try
            {
                var obj = JObject.Parse(raw);
                if (obj["ok"]?.Value<bool>() == true)
                {
                    string dialect = (string)obj["dialect"] ?? "SMB2";
                    int shares = (int?)obj["shareCount"] ?? 0;
                    bool restricted = obj["shareEnumRestricted"]?.Value<bool>() == true;
                    string msg = shares > 0
                        ? $"连接成功（{dialect}，发现 {shares} 个共享）"
                        : restricted
                            ? $"连接成功（{dialect}；共享枚举受限，建议填写默认共享名）"
                            : $"连接成功（{dialect}）";
                    done?.Invoke(true, msg);
                }
                else
                {
                    string err = (string)obj["error"] ?? "连接失败";
                    done?.Invoke(false, SmbRules.RedactSensitive(err, password ?? ""));
                }
            }
            catch (Exception)
            {
                done?.Invoke(false, "SMB 连接测试响应解析失败");
            }
#else
            yield return null;
            done?.Invoke(true, "预览模式已跳过真实 SMB 握手");
#endif
        }

        public IEnumerator Browse(
            SmbServerEntry server,
            string share,
            string relativePath,
            int page,
            SmbSortMode sort,
            Action<SmbBrowseResult> done,
            Func<bool> canceled = null)
        {
            if (server == null)
            {
                done?.Invoke(new SmbBrowseResult());
                yield break;
            }
            if (store.IsVaultLocked)
            {
                done?.Invoke(new SmbBrowseResult { Error = "系统密钥库暂时不可用，请先在「管理 SMB」中重试解锁" });
                yield break;
            }

            string cleanShare = "";
            if (!string.IsNullOrWhiteSpace(share))
            {
                if (!SmbRules.TryNormalizeShareName(share, out cleanShare))
                {
                    done?.Invoke(new SmbBrowseResult { Error = "SMB 共享名无效" });
                    yield break;
                }
            }
            if (!SmbRules.TryNormalizeRelativePath(relativePath, out string cleanRel))
            {
                done?.Invoke(new SmbBrowseResult { Error = "SMB 目录路径非法，已拒绝访问" });
                yield break;
            }

            store.SyncServerToNativeRegistry(server);

            string cacheKey = $"{server.Id}|{cleanShare}|{cleanRel}";
            CachedListing listing = null;
            if (cache.TryGetValue(cacheKey, out var cached) &&
                cached.AuthVersion == store.AuthVersion &&
                Time.unscaledTime - cached.CachedAt <= CacheTtlSeconds)
            {
                listing = cached;
            }

            if (listing == null)
            {
                List<SmbDirectoryItem> rawEntries = null;
                bool truncated = false;
                string fetchErr = "";
                string fetchErrKind = "";
                yield return FetchEntries(server, cleanShare, cleanRel, canceled, (list, isTrunc, err, errKind) =>
                {
                    rawEntries = list;
                    truncated = isTrunc;
                    fetchErr = err;
                    fetchErrKind = errKind ?? "";
                });
                if (canceled != null && canceled()) yield break;
                bool shareEnumRestrictedFallback = string.IsNullOrEmpty(cleanShare) &&
                    !string.IsNullOrEmpty(server.DefaultShare) &&
                    ((string.IsNullOrEmpty(fetchErr) && (rawEntries == null || rawEntries.Count == 0)) ||
                     string.Equals(fetchErrKind, "SHARE_ENUM_RESTRICTED", StringComparison.OrdinalIgnoreCase));
                if (shareEnumRestrictedFallback)
                {
                    rawEntries = new List<SmbDirectoryItem>
                    {
                        new SmbDirectoryItem
                        {
                            Name = server.DefaultShare,
                            RelativePath = "",
                            IsDirectory = true,
                            IsShare = true,
                            Remark = "默认共享"
                        }
                    };
                    listing = CreateCachedListing(rawEntries, false);
                }
                else if (!string.IsNullOrEmpty(fetchErr))
                {
                    done?.Invoke(new SmbBrowseResult { Error = fetchErr });
                    yield break;
                }
                else
                {
                    rawEntries ??= new List<SmbDirectoryItem>();
                    listing = CreateCachedListing(rawEntries, truncated);
                    cache[cacheKey] = listing;
                }
            }

            var result = BuildPagedResult(server, cleanShare, cleanRel, listing, page, sort);
            done?.Invoke(result);
        }

        CachedListing CreateCachedListing(List<SmbDirectoryItem> rawEntries, bool truncated)
        {
            var posterByStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var subsByStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (rawEntries != null)
            {
                for (int i = 0; i < rawEntries.Count; i++)
                {
                    var e = rawEntries[i];
                    if (e == null || e.IsDirectory) continue;
                    if (SmbRules.IsImageFilename(e.Name))
                    {
                        string iStem = SmbRules.ExtractStem(e.Name);
                        if (iStem.Length > 0 && !posterByStem.ContainsKey(iStem))
                            posterByStem[iStem] = e.RelativePath;
                    }
                    else if (SmbRules.IsSubtitleFilename(e.Name))
                    {
                        string sStem = SmbRules.ExtractStem(e.Name);
                        if (sStem.Length == 0) continue;
                        AddSubIndex(subsByStem, sStem, e.RelativePath);
                        int dot = sStem.IndexOf('.');
                        while (dot > 0 && dot + 1 < sStem.Length)
                        {
                            AddSubIndex(subsByStem, sStem.Substring(0, dot), e.RelativePath);
                            dot = sStem.IndexOf('.', dot + 1);
                        }
                    }
                }
            }
            return new CachedListing
            {
                AuthVersion = store.AuthVersion,
                CachedAt = Time.unscaledTime,
                Truncated = truncated,
                Entries = rawEntries ?? new List<SmbDirectoryItem>(),
                PosterByStem = posterByStem,
                SubsByStem = subsByStem
            };
        }

        static void AddSubIndex(Dictionary<string, List<string>> map, string stem, string relPath)
        {
            if (!map.TryGetValue(stem, out var list))
            {
                list = new List<string>(2);
                map[stem] = list;
            }
            list.Add(relPath);
        }

        static string LookupPoster(Dictionary<string, string> posterByStem, string vStem)
        {
            if (posterByStem == null || posterByStem.Count == 0 || string.IsNullOrEmpty(vStem)) return "";
            if (posterByStem.TryGetValue(vStem, out string p)) return p;
            if (posterByStem.TryGetValue(vStem + "-poster", out p)) return p;
            if (posterByStem.TryGetValue(vStem + "-thumb", out p)) return p;
            if (posterByStem.TryGetValue(vStem + "-fanart", out p)) return p;
            return "";
        }

        IEnumerator FetchEntries(
            SmbServerEntry server,
            string share,
            string relativePath,
            Func<bool> canceled,
            Action<List<SmbDirectoryItem>, bool, string, string> done)
        {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            bool listingShares = string.IsNullOrEmpty(share);
            long reqId = listingShares
                ? StartAndroidListShares(server.Id)
                : StartAndroidListDirectory(server.Id, share, relativePath, SmbRules.MaxBrowseEntries);
            if (reqId <= 0)
            {
                done?.Invoke(null, false, "无法发起 SMB 目录请求", "ERROR");
                yield break;
            }
            string raw = null;
            yield return PollAndroidJson(reqId, canceled, r => raw = r);
            if (canceled != null && canceled()) yield break;
            if (string.IsNullOrEmpty(raw))
            {
                done?.Invoke(null, false, "SMB 目录请求无响应", "NETWORK");
                yield break;
            }
            try
            {
                var obj = JObject.Parse(raw);
                if (obj["ok"]?.Value<bool>() != true)
                {
                    string err = (string)obj["error"] ?? "读取 SMB 目录失败";
                    string errKind = (string)obj["errorKind"] ?? "ERROR";
                    done?.Invoke(null, false, SmbRules.RedactSensitive(err, server.Password ?? ""), errKind);
                    yield break;
                }
                bool truncated = obj["truncated"]?.Value<bool>() == true;
                var entries = new List<SmbDirectoryItem>();
                if (listingShares)
                {
                    if (obj["shares"] is JArray shares)
                    {
                        for (int i = 0; i < shares.Count; i++)
                        {
                            var row = shares[i] as JObject;
                            string sName = ((string)row?["name"] ?? "").Trim();
                            if (SmbRules.IsHiddenOrAdminShare(sName)) continue;
                            if (!SmbRules.TryNormalizeShareName(sName, out string safeShare)) continue;
                            entries.Add(new SmbDirectoryItem
                            {
                                Name = safeShare,
                                RelativePath = "",
                                IsDirectory = true,
                                IsShare = true,
                                Remark = ((string)row?["remark"] ?? "").Trim()
                            });
                        }
                    }
                }
                else
                {
                    if (obj["entries"] is JArray arr)
                    {
                        for (int i = 0; i < arr.Count; i++)
                        {
                            var row = arr[i] as JObject;
                            string name = ((string)row?["name"] ?? "").Trim();
                            if (SmbRules.IsHiddenSystemEntry(name) || !SmbRules.IsSafeSingleSegment(name))
                                continue;
                            if (!SmbRules.TryJoinRelativePath(relativePath, name, out string childRel))
                                continue;
                            entries.Add(new SmbDirectoryItem
                            {
                                Name = name,
                                RelativePath = childRel,
                                IsDirectory = row?["isDir"]?.Value<bool>() == true,
                                IsShare = false,
                                SizeBytes = Math.Max(0L, (long?)row?["size"] ?? 0L),
                                ModifiedUtcMs = Math.Max(0L, (long?)row?["modifiedMs"] ?? 0L)
                            });
                        }
                    }
                }
                done?.Invoke(entries, truncated, "", "");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbClient] FetchEntries parse error: " + ex.GetType().Name);
                done?.Invoke(null, false, "解析 SMB 目录数据失败", "PROTOCOL");
            }
#else
            yield return null;
            done?.Invoke(new List<SmbDirectoryItem>(), false, "桌面预览模式无法建立真实 SMB 连接，请在 PICO 头显端访问", "UNSUPPORTED");
#endif
        }

        SmbBrowseResult BuildPagedResult(
            SmbServerEntry server,
            string share,
            string relativePath,
            CachedListing listing,
            int page,
            SmbSortMode sort)
        {
            var rawEntries = listing.Entries;
            var res = new SmbBrowseResult { Truncated = listing.Truncated };
            if (string.IsNullOrEmpty(share))
            {
                var sortedShares = SmbRules.SortEntries(rawEntries, sort);
                SmbRules.ComputePageSlice(sortedShares.Count, page, SmbRules.DefaultPageSize,
                    out int start, out int count, out int totalPages, out bool hasPrev, out bool hasNext);
                res.Page = Math.Max(1, Math.Min(page, totalPages));
                res.Total = sortedShares.Count;
                res.TotalPages = totalPages;
                res.HasPrevious = hasPrev;
                res.HasNext = hasNext;
                for (int i = start; i < start + count; i++)
                {
                    var sh = sortedShares[i];
                    res.Items.Add(new CatalogMedia
                    {
                        Source = SmbRules.SourceId,
                        Group = SmbRules.FolderGroup,
                        Uri = SmbRules.BuildCatalogItemUri(server.Id, sh.Name, ""),
                        Value = sh.Name,
                        Title = sh.Name,
                        Author = string.IsNullOrEmpty(sh.Remark) ? "SMB 共享" : sh.Remark
                    });
                }
                return res;
            }

            var displayable = new List<SmbDirectoryItem>();
            for (int i = 0; i < rawEntries.Count; i++)
            {
                var e = rawEntries[i];
                if (e.IsDirectory || SmbRules.IsVideoFilename(e.Name)) displayable.Add(e);
            }

            var posterByStem = listing.PosterByStem;
            var subsByStem = listing.SubsByStem;
            var sorted = SmbRules.SortEntries(displayable, sort);
            var mediaList = new List<CatalogMedia>(sorted.Count);
            for (int i = 0; i < sorted.Count; i++)
            {
                var e = sorted[i];
                string itemUri = SmbRules.BuildCatalogItemUri(server.Id, share, e.RelativePath);
                if (e.IsDirectory)
                {
                    mediaList.Add(new CatalogMedia
                    {
                        Source = SmbRules.SourceId,
                        Group = SmbRules.FolderGroup,
                        Uri = itemUri,
                        Value = e.RelativePath,
                        Title = e.Name,
                        Author = "文件夹"
                    });
                    continue;
                }

                string vStem = SmbRules.ExtractStem(e.Name);
                string posterPath = LookupPoster(posterByStem, vStem);
                if (subsByStem != null && vStem.Length > 0 && subsByStem.TryGetValue(vStem, out var matchedSubs) && matchedSubs.Count > 0)
                    siblingSubtitles[itemUri] = matchedSubs;
                else
                    siblingSubtitles.Remove(itemUri);

                bool vr = RemoteMediaRules.TryDetectVrAndStereoFromFilename(e.Name, out string proj, out string layout);
                var cm = new CatalogMedia
                {
                    Source = SmbRules.SourceId,
                    Uri = itemUri,
                    Value = e.RelativePath,
                    Title = e.Name,
                    Author = share,
                    FileBytes = e.SizeBytes,
                    Projection = proj,
                    Layout = layout,
                    Native = vr && (layout == "sbs" || layout == "tb"),
                    SmbPosterPath = posterPath
                };
                mediaList.Add(cm);
                res.DirectoryVideos.Add(cm);
            }

            SmbRules.ComputePageSlice(mediaList.Count, page, SmbRules.DefaultPageSize,
                out int startIdx, out int take, out int pages, out bool prev, out bool next);
            res.Page = Math.Max(1, Math.Min(page, pages));
            res.Total = mediaList.Count;
            res.TotalPages = pages;
            res.HasPrevious = prev;
            res.HasNext = next;
            for (int i = startIdx; i < startIdx + take; i++)
                res.Items.Add(mediaList[i]);
            return res;
        }

        public IEnumerator LoadThumbnail(
            string serverId,
            string share,
            string relativePath,
            bool isImage,
            int maxEdge,
            Action<Texture2D> done,
            Func<bool> canceled = null)
        {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            var server = store.FindById(serverId);
            if (server == null || string.IsNullOrEmpty(share) || string.IsNullOrEmpty(relativePath))
            {
                done?.Invoke(null);
                yield break;
            }
            if (store.IsVaultLocked && server.AuthMode != SmbRules.AuthGuest)
            {
                done?.Invoke(null);
                yield break;
            }
            if (!SmbRules.TryNormalizeShareName(share, out string safeShare) ||
                !SmbRules.TryNormalizeRelativePath(relativePath, out string safePath) ||
                safePath.Length == 0)
            {
                done?.Invoke(null);
                yield break;
            }
            store.SyncServerToNativeRegistry(server);
            long reqId = StartAndroidThumbnail(server.Id, safeShare, safePath, isImage, maxEdge);
            if (reqId <= 0)
            {
                done?.Invoke(null);
                yield break;
            }
            byte[] packet = null;
            yield return PollAndroidBinary(reqId, canceled, b => packet = b);
            if (canceled != null && canceled()) yield break;
            done?.Invoke(CreateTextureFromRgbaPacket(packet));
#else
            yield return null;
            done?.Invoke(null);
#endif
        }

        public IEnumerator ResolvePlayback(CatalogMedia media, Action<PlaybackSourceDescriptor> done)
        {
            if (media == null || !SmbRules.TryParseCatalogItemUri(media.Uri, out string serverId, out string share, out string relPath) ||
                string.IsNullOrEmpty(relPath))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Source = SmbRules.SourceId, Error = "SMB 视频地址无效" });
                yield break;
            }
            if (store.IsVaultLocked)
            {
                done?.Invoke(new PlaybackSourceDescriptor { Source = SmbRules.SourceId, Error = "SMB 密钥库已锁定，请先在「管理 SMB」中解锁" });
                yield break;
            }
            var server = store.FindById(serverId);
            if (server == null)
            {
                done?.Invoke(new PlaybackSourceDescriptor { Source = SmbRules.SourceId, Error = "对应的 SMB 服务器配置已删除" });
                yield break;
            }

            // Ensure runtime credentials are synced in memory before PlayerAPI opens SmbDataSource.
            store.SyncServerToNativeRegistry(server);

            string mediaUri = SmbRules.BuildMediaUri(server.Host, server.Port, share, relPath);
            if (string.IsNullOrEmpty(mediaUri))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Source = SmbRules.SourceId, Error = "无法构造安全的 SMB 播放路径" });
                yield break;
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // Opaque server UUID only — passwords NEVER enter PlaybackSourceDescriptor or JSON.
                [SmbRules.HeaderServerId] = server.Id
            };
            // Use opaque deterministic hash as ContentKey so raw NAS share/folder paths never leak into playback logs.
            string opaqueContentKey = "smb:" + PlaybackSourceDescriptor.ComputeShortHash(media.Uri ?? "");
            var desc = PlaybackSourceDescriptor.FromSingleUrl(
                opaqueContentKey,
                SmbRules.SourceId,
                mediaUri,
                headers: headers,
                seekable: true,
                bypassCache: true,
                strictOriginHeaders: true);
            desc.Title = string.IsNullOrWhiteSpace(media.Title) ? SmbRules.ExtractFileName(relPath) : media.Title;
            desc.AllowPcRtx3D = false;
            desc.AuthVersion = store.AuthVersion;
            desc.DurationSeconds = media.Duration;
            desc.ViewType = string.IsNullOrWhiteSpace(media.Projection) ? "flat" : media.Projection;
            desc.StereoMode = string.IsNullOrWhiteSpace(media.Layout) ? "mono" : media.Layout;

            if (!siblingSubtitles.ContainsKey(media.Uri))
            {
                string parentDir = SmbRules.TryGetParentRelativePath(relPath, out string pDir) ? pDir : "";
                string dirKey = $"{server.Id}|{share}|{parentDir}";
                CachedListing dirListing = null;
                if (cache.TryGetValue(dirKey, out var cachedDir) &&
                    cachedDir.AuthVersion == store.AuthVersion &&
                    Time.unscaledTime - cachedDir.CachedAt <= CacheTtlSeconds)
                {
                    dirListing = cachedDir;
                }
                else
                {
                    List<SmbDirectoryItem> fetched = null;
                    bool isTrunc = false;
                    string err = "";
                    yield return FetchEntries(server, share, parentDir, null, (list, trunc, e, _) =>
                    {
                        fetched = list;
                        isTrunc = trunc;
                        err = e ?? "";
                    });
                    if (string.IsNullOrEmpty(err) && fetched != null)
                    {
                        dirListing = CreateCachedListing(fetched, isTrunc);
                        cache[dirKey] = dirListing;
                    }
                }
                if (dirListing != null)
                {
                    string videoStem = SmbRules.ExtractStem(relPath);
                    if (videoStem.Length > 0 && dirListing.SubsByStem != null &&
                        dirListing.SubsByStem.TryGetValue(videoStem, out var foundSubs) && foundSubs.Count > 0)
                    {
                        siblingSubtitles[media.Uri] = foundSubs;
                    }
                }
            }

            if (siblingSubtitles.TryGetValue(media.Uri, out var subPaths) && subPaths != null)
            {
                for (int i = 0; i < subPaths.Count; i++)
                {
                    string subUri = SmbRules.BuildMediaUri(server.Host, server.Port, share, subPaths[i]);
                    if (string.IsNullOrEmpty(subUri)) continue;
                    string leaf = SmbRules.ExtractFileName(subPaths[i]);
                    string mime = SmbRules.InferSidecarSubtitleMimeType(leaf);
                    if (string.IsNullOrEmpty(mime)) continue;
                    var subSpec = new ExternalSubtitleSpec
                    {
                        Uri = subUri,
                        Label = leaf,
                        Language = "",
                        MimeType = mime
                    };
                    subSpec.Headers[SmbRules.HeaderServerId] = server.Id;
                    desc.ExternalSubtitles.Add(subSpec);
                }
            }

            done?.Invoke(desc);
        }

        static Texture2D CreateTextureFromRgbaPacket(byte[] packet)
        {
            if (packet == null || packet.Length < 16) return null;
            int w = packet[0] | (packet[1] << 8) | (packet[2] << 16) | (packet[3] << 24);
            int h = packet[4] | (packet[5] << 8) | (packet[6] << 16) | (packet[7] << 24);
            if (w <= 0 || h <= 0 || w > 1024 || h > 1024) return null;
            long expected = 12L + (long)w * h * 4L;
            if (packet.Length != expected) return null;
            Texture2D tex = null;
            try
            {
                tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
                {
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear
                };
                var pixels = new byte[w * h * 4];
                Buffer.BlockCopy(packet, 12, pixels, 0, pixels.Length);
                tex.LoadRawTextureData(pixels);
                tex.Apply(false, true);
                return tex;
            }
            catch (Exception)
            {
                if (tex != null) UnityEngine.Object.Destroy(tex);
                return null;
            }
        }

#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        static long StartAndroidDiscoverLan()
        {
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                return bridge.CallStatic<long>("startDiscoverLan", activity);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbClient] startDiscoverLan failed: " + ex.GetType().Name);
                return 0L;
            }
        }

        static long StartAndroidProbe(SmbServerEntry clean, string password)
        {
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                return bridge.CallStatic<long>("startProbeServer",
                    clean.Host, clean.Port, clean.AuthMode, clean.Domain ?? "", clean.Username ?? "",
                    password ?? "", clean.DefaultShare ?? "");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbClient] startProbeServer failed: " + ex.GetType().Name);
                return 0L;
            }
        }

        static long StartAndroidListShares(string serverId)
        {
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                return bridge.CallStatic<long>("startListShares", serverId);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbClient] startListShares failed: " + ex.GetType().Name);
                return 0L;
            }
        }

        static long StartAndroidListDirectory(string serverId, string share, string relativePath, int maxEntries)
        {
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                return bridge.CallStatic<long>("startListDirectory", serverId, share, relativePath ?? "", maxEntries);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbClient] startListDirectory failed: " + ex.GetType().Name);
                return 0L;
            }
        }

        static long StartAndroidThumbnail(string serverId, string share, string relativePath, bool isImage, int maxEdge)
        {
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                return bridge.CallStatic<long>("startDecodeThumbnail", serverId, share, relativePath, isImage, maxEdge);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbClient] startDecodeThumbnail failed: " + ex.GetType().Name);
                return 0L;
            }
        }

        static void CancelAndroidRequest(long reqId)
        {
            if (reqId <= 0L) return;
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                bridge.CallStatic("cancelRequest", reqId);
            }
            catch (Exception) { }
        }

        static IEnumerator PollAndroidJson(long reqId, Func<bool> canceled, Action<string> done)
        {
            using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
            float deadline = Time.unscaledTime + 25f;
            while (true)
            {
                if (canceled != null && canceled())
                {
                    CancelAndroidRequest(reqId);
                    yield break;
                }
                string res = null;
                try { res = bridge.CallStatic<string>("pollJsonResult", reqId); }
                catch (Exception)
                {
                    done?.Invoke(null);
                    yield break;
                }
                if (res != null)
                {
                    done?.Invoke(res);
                    yield break;
                }
                if (Time.unscaledTime > deadline)
                {
                    CancelAndroidRequest(reqId);
                    done?.Invoke("{\"ok\":false,\"error\":\"SMB 请求超时，请检查网络连接\"}");
                    yield break;
                }
                yield return null;
            }
        }

        static IEnumerator PollAndroidBinary(long reqId, Func<bool> canceled, Action<byte[]> done)
        {
            using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
            float deadline = Time.unscaledTime + 15f;
            while (true)
            {
                if (canceled != null && canceled())
                {
                    CancelAndroidRequest(reqId);
                    yield break;
                }
                sbyte[] raw = null;
                try { raw = bridge.CallStatic<sbyte[]>("pollBinaryResult", reqId); }
                catch (Exception)
                {
                    done?.Invoke(null);
                    yield break;
                }
                if (raw != null)
                {
                    if (raw.Length == 0)
                    {
                        done?.Invoke(null);
                        yield break;
                    }
                    var bytes = new byte[raw.Length];
                    Buffer.BlockCopy(raw, 0, bytes, 0, raw.Length);
                    done?.Invoke(bytes);
                    yield break;
                }
                if (Time.unscaledTime > deadline)
                {
                    CancelAndroidRequest(reqId);
                    done?.Invoke(null);
                    yield break;
                }
                yield return null;
            }
        }
#endif
    }
}
