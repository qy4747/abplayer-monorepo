using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    internal sealed class CloudBrowseResult
    {
        public List<CatalogMedia> Items = new();
        public IReadOnlyList<CatalogMedia> Directory;
        public readonly Dictionary<string, long> Modified = new(StringComparer.Ordinal);
        public CloudSort Order = CloudSort.Provider;
        public int Page = 1;
        public int Total;
        public int PageSize = CloudDriveRules.PageSize;
        public bool HasNext;
        public bool Truncated;
        public string Error = "";

        public CloudBrowseResult Slice(int page, CloudSort sort)
        {
            if (sort == CloudSort.Provider || !string.IsNullOrEmpty(Error)) return this;
            if (Order != sort)
            {
                Items = CloudDriveRules.OrderDirectory(Items, sort,
                    m => m.Group == RemoteMediaRules.CloudDriveFolderGroup, m => m.Title, m => m.Value, Modified);
                Order = sort;
            }
            var range = CloudDriveRules.PageRange(Items.Count, page);
            return new CloudBrowseResult
            {
                Directory = Items, Items = Items.GetRange(range.Start, range.Count),
                Page = range.Page, Total = Items.Count, HasNext = range.HasNext, Truncated = Truncated
            };
        }
    }

    internal sealed class Cloud115QrSession
    {
        public string ClientId = "";
        public string Verifier = "";
        public string Uid = "";
        public long Time;
        public string Sign = "";
        public string QrCode = "";
    }

    /// <summary>
    /// Standalone cloud-drive client for WebDAV (via HttpClientHandler for PROPFIND),
    /// OpenList/AList native API, and 115 Open Platform (OAuth2 PKCE device-code).
    /// All authenticated UnityWebRequests disable automatic redirects (redirectLimit = 0).
    /// </summary>
    internal sealed class CloudDriveClient
    {
        const int PageSize = CloudDriveRules.PageSize;
        const float DirCacheTtlSeconds = 60f;
        const int HttpTimeoutSeconds = 15;

        // Unity .NET Standard 2.1 exposes HttpClientHandler (not SocketsHttpHandler).
        static readonly HttpClient DavHttp = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromSeconds(HttpTimeoutSeconds)
        };

        static readonly HttpMethod PropfindMethod = new HttpMethod("PROPFIND");

        sealed class CachedListing
        {
            public float CachedAt;
            public int AuthVersion;
            public CloudBrowseResult Result;
        }

        sealed class Token115
        {
            public string access_token = "";
            public string refresh_token = "";
            public long expires_at;
        }

        sealed class CachedMediaMeta
        {
            public string DriveId = "";
            public string ItemId = "";
            public string Name = "";
            public string Sign = "";
            public long FileBytes;
        }

        readonly CloudDriveStore store;
        readonly Dictionary<string, CachedListing> dirCache = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> openListJwt = new(StringComparer.Ordinal);
        readonly Dictionary<string, bool> refreshing115 = new(StringComparer.Ordinal);
        readonly Dictionary<string, bool> lastRefresh115Ok = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> lastRefresh115Err = new(StringComparer.Ordinal);
        readonly Dictionary<string, CachedMediaMeta> itemMeta = new(StringComparer.Ordinal);
        readonly Dictionary<string, List<(string Name, string ItemId, string Sign)>> dirSubtitles = new(StringComparer.Ordinal);
        readonly Dictionary<string, List<CatalogMedia>> dirLyrics = new(StringComparer.Ordinal);
        readonly Dictionary<string, CatalogMedia> dirFolderCover = new(StringComparer.Ordinal);

        readonly bool lounge;
        bool IncludeFile(string name) => lounge
            ? LoungeRules.IsFile(name)
            : (RemoteMediaRules.IsVideoFilename(name) || LoungeRules.IsArchive(name) || LoungeRules.IsMusic(name));

        static bool IsCoverSidecarStem(string stem) =>
            stem.Equals("poster", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("cover", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("folder", StringComparison.OrdinalIgnoreCase);

        static bool IsLyricsFilename(string name) =>
            !string.IsNullOrEmpty(name) && name.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase);

        internal CatalogMedia TryGetSidecarLyricsMedia(string driveId, string folderKey, string audioFilename)
        {
            if (string.IsNullOrEmpty(driveId) || string.IsNullOrEmpty(audioFilename)) return null;
            string stem = Path.GetFileNameWithoutExtension(audioFilename);
            if (string.IsNullOrEmpty(stem)) return null;
            if (!TryLookupFolderDict(dirLyrics, driveId, folderKey, out var list) || list == null) return null;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(list[i].Title ?? ""), stem, StringComparison.OrdinalIgnoreCase))
                    return list[i];
            }
            return null;
        }

        internal CatalogMedia TryGetFolderCoverMedia(string driveId, string folderKey)
        {
            if (string.IsNullOrEmpty(driveId)) return null;
            return TryLookupFolderDict(dirFolderCover, driveId, folderKey, out var cover) ? cover : null;
        }

        static bool TryLookupFolderDict<T>(Dictionary<string, T> dict, string driveId, string folderKey, out T value)
        {
            string raw = folderKey ?? "";
            if (dict.TryGetValue(driveId + "|" + raw, out value)) return true;
            string norm = CloudDriveRules.NormalizePath(raw);
            if (norm != raw && dict.TryGetValue(driveId + "|" + norm, out value)) return true;
            value = default;
            return false;
        }

        public CloudDriveClient(CloudDriveStore store, bool lounge = false)
        {
            this.store = store;
            this.lounge = lounge;
            if (!lounge) this.store.Changed += ClearTransientCaches;
        }

        public void ClearTransientCaches()
        {
            dirCache.Clear();
            openListJwt.Clear();
            dirLyrics.Clear();
            dirFolderCover.Clear();
        }

        public bool IsTokenAuthForUri(string uri)
        {
            if (!RemoteMediaRules.TryParseCloudItemUri(uri, out string driveId, out _)) return false;
            var drive = store.FindById(driveId);
            return drive != null && CloudDriveRules.IsTokenAuthMode(drive.Kind, drive.AuthMode);
        }

        public bool TryGetImageRequestAuth(string url, out string headerName, out string headerValue, out bool matched)
        {
            headerName = "";
            headerValue = "";
            matched = false;
            var drive = RemoteMediaRules.SelectBestPrefixMatch(
                store.Drives, d => d.Id, d => d.BaseUrl, store.ActiveDriveId, url);
            if (drive == null) return false;
            matched = true;
            if (drive.Kind == RemoteMediaRules.KindWebDav && drive.AuthMode == RemoteMediaRules.AuthBasic && !string.IsNullOrEmpty(drive.Secret))
            {
                headerName = "Authorization";
                headerValue = CloudDriveRules.BuildBasicAuthHeader(drive.Username, drive.Secret);
                return true;
            }
            return false;
        }

        public IEnumerator Probe(CloudDriveEntry drive, string rawSecret, Action<bool, string> done)
        {
            if (!CloudDriveStore.ValidateAndNormalize(drive, rawSecret, out var clean, out var err))
            {
                done?.Invoke(false, err);
                yield break;
            }
            clean.Secret = rawSecret ?? "";
            if (clean.Kind == RemoteMediaRules.Kind115Open)
            {
                string cid = string.IsNullOrEmpty(clean.ClientId) ? CloudDriveStore.GetDefault115ClientId() : clean.ClientId;
                if (string.IsNullOrEmpty(clean.Secret))
                {
                    done?.Invoke(true, string.IsNullOrEmpty(cid)
                        ? "已保存（请补充 client_id 并在头显网盘页扫码登录）"
                        : "请在头显端网盘页扫码登录");
                    yield break;
                }
                CloudBrowseResult res = null;
                yield return Browse115(clean, "0", 1, r => res = r, timeoutSec: 5);
                done?.Invoke(res != null && string.IsNullOrEmpty(res.Error), res?.Error ?? "115 验证失败");
                yield break;
            }
            if (clean.Kind == RemoteMediaRules.KindWebDav)
            {
                yield return ProbeWebDav(clean, 5, done);
                yield break;
            }
            yield return ProbeOpenList(clean, 5, done);
        }

        public IEnumerator Browse(CloudDriveEntry drive, string folderId, int page, bool forceRefresh, Action<CloudBrowseResult> done,
            CloudSort sort = CloudSort.Provider, Func<bool> cancelled = null)
        {
            if (drive == null)
            {
                done?.Invoke(new CloudBrowseResult { Error = "未选择网盘连接" });
                yield break;
            }
            // The lounge keeps its existing server-page walk. A complete directory is reusable for every sort.
            if (drive.Kind == RemoteMediaRules.KindWebDav && sort == CloudSort.Provider) sort = CloudSort.NameAscending;
            int serverPage = sort == CloudSort.Provider ? Math.Max(page, 1) : 0;
            string cacheKey = $"{drive.Id}|{serverPage}|{folderId}";
            if (!forceRefresh && dirCache.TryGetValue(cacheKey, out var cached) &&
                cached.AuthVersion == store.AuthVersion &&
                Time.unscaledTime - cached.CachedAt < DirCacheTtlSeconds &&
                !(cached.Result.Truncated && drive.Kind == RemoteMediaRules.Kind115Open && cached.Result.Order != sort))
            {
                done?.Invoke(cached.Result.Slice(page, sort));
                yield break;
            }

            int listingAuth = store.AuthVersion;
            CloudBrowseResult result = null;
            if (drive.Kind == RemoteMediaRules.KindWebDav)
                yield return BrowseWebDav(drive, folderId, r => result = r);
            else if (drive.Kind == RemoteMediaRules.KindOpenList)
                yield return BrowseOpenList(drive, folderId, page, r => result = r, sort, cancelled);
            else if (drive.Kind == RemoteMediaRules.Kind115Open)
                yield return Browse115(drive, folderId, page, r => result = r, sort: sort, cancelled: cancelled);
            else
                result = new CloudBrowseResult { Error = "不支持的网盘协议" };

            if (cancelled?.Invoke() == true) yield break;
            result ??= new CloudBrowseResult { Error = "读取目录失败" };
            // A directory returned after account replacement must not populate the new account's cache.
            if (drive.Kind != RemoteMediaRules.Kind115Open && store.AuthVersion != listingAuth)
                result = new CloudBrowseResult { Error = "网盘连接已更改，请刷新" };
            if (string.IsNullOrEmpty(result.Error))
            {
                if (dirCache.Count >= 6 && !dirCache.ContainsKey(cacheKey))
                {
                    string oldest = null;
                    foreach (var pair in dirCache)
                        if (oldest == null || pair.Value.CachedAt < dirCache[oldest].CachedAt) oldest = pair.Key;
                    if (oldest != null) dirCache.Remove(oldest);
                }
                dirCache[cacheKey] = new CachedListing
                {
                    CachedAt = Time.unscaledTime,
                    AuthVersion = store.AuthVersion,
                    Result = result
                };
            }
            done?.Invoke(result.Slice(page, sort));
        }

        public IEnumerator ResolvePlayback(CatalogMedia media, bool forceRefresh, Action<PlaybackSourceDescriptor> done)
        {
            if (media == null || !RemoteMediaRules.TryParseCloudItemUri(media.Uri, out string driveId, out string itemId))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "无效的网盘媒体标识", AllowPcRtx3D = false });
                yield break;
            }
            var drive = store.FindById(driveId);
            if (drive == null)
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "找不到对应的网盘连接，请刷新后重试", AllowPcRtx3D = false });
                yield break;
            }

            if (drive.Kind == RemoteMediaRules.KindWebDav)
            {
                ResolveWebDav(drive, itemId, media, done);
                yield break;
            }
            if (drive.Kind == RemoteMediaRules.KindOpenList)
            {
                yield return ResolveOpenList(drive, itemId, media, forceRefresh, done);
                yield break;
            }
            if (drive.Kind == RemoteMediaRules.Kind115Open)
            {
                yield return Resolve115(drive, itemId, media, forceRefresh, done);
                yield break;
            }
            done?.Invoke(new PlaybackSourceDescriptor { Error = "不支持的网盘协议", AllowPcRtx3D = false });
        }

        #region WebDAV

        IEnumerator ProbeWebDav(CloudDriveEntry drive, int timeoutSec, Action<bool, string> done)
        {
            string url = WebDavXmlParser.BuildItemUrl(drive.BaseUrl, drive.RootPath);
            if (string.IsNullOrEmpty(url)) { done?.Invoke(false, "WebDAV 地址无效"); yield break; }
            Task<(int code, string body, string err)> task = RunDavPropfindAsync(url, drive, "0", timeoutSec);
            while (!task.IsCompleted) yield return null;
            var r = task.Result;
            if (!string.IsNullOrEmpty(r.err)) { done?.Invoke(false, r.err); yield break; }
            if (r.code == 207 || r.code == 200 || r.code == 204) { done?.Invoke(true, ""); yield break; }
            if (r.code == 401 || r.code == 403) { done?.Invoke(false, "WebDAV 鉴权失败，请检查账号密码"); yield break; }
            done?.Invoke(false, $"WebDAV 返回 HTTP {r.code}");
        }

        IEnumerator BrowseWebDav(CloudDriveEntry drive, string folderPath, Action<CloudBrowseResult> done)
        {
            string rel = CloudDriveRules.NormalizePath(folderPath);
            string url = WebDavXmlParser.BuildItemUrl(drive.BaseUrl, rel);
            if (string.IsNullOrEmpty(url)) { done?.Invoke(new CloudBrowseResult { Error = "WebDAV 地址无效" }); yield break; }
            if (!url.EndsWith("/", StringComparison.Ordinal)) url += "/";

            var task = RunDavPropfindAsync(url, drive, "1", HttpTimeoutSeconds);
            while (!task.IsCompleted) yield return null;
            var r = task.Result;
            if (!string.IsNullOrEmpty(r.err)) { done?.Invoke(new CloudBrowseResult { Error = r.err }); yield break; }
            if (r.code == 401 || r.code == 403) { done?.Invoke(new CloudBrowseResult { Error = "WebDAV 鉴权失败，请在「管理网盘」检查账号密码" }); yield break; }
            if (r.code == 404) { done?.Invoke(new CloudBrowseResult { Error = "目录不存在或已移除" }); yield break; }
            if (r.code >= 300 && r.code < 400) { done?.Invoke(new CloudBrowseResult { Error = "WebDAV 发生重定向，请检查配置地址（如 HTTPS 或末尾路径）" }); yield break; }
            if (r.code != 207 && r.code != 200) { done?.Invoke(new CloudBrowseResult { Error = $"WebDAV 返回 HTTP {r.code}" }); yield break; }

            if (!WebDavXmlParser.TryParseMultiStatus(r.body, drive.BaseUrl, rel, out var parsed, out bool truncated, out string parseErr))
            {
                done?.Invoke(new CloudBrowseResult { Error = parseErr });
                yield break;
            }

            var folders = new List<CatalogMedia>();
            var videos = new List<CatalogMedia>();
            var images = new List<CatalogMedia>();
            var lyrics = new List<CatalogMedia>();
            var subs = new List<(string Name, string ItemId, string Sign)>();
            var imagesByStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string folderPosterPath = "";
            CatalogMedia folderCoverMedia = null;
            var res = new CloudBrowseResult { Truncated = truncated };
            for (int i = 0; i < parsed.Count; i++)
            {
                var e = parsed[i];
                if (e.ModifiedUtcMs > 0) res.Modified[e.RelativePath] = e.ModifiedUtcMs;
                if (e.IsCollection)
                {
                    folders.Add(new CatalogMedia
                    {
                        Source = RemoteMediaRules.CloudDriveSourceId,
                        Group = RemoteMediaRules.CloudDriveFolderGroup,
                        Value = e.RelativePath,
                        Title = e.Name,
                        Uri = RemoteMediaRules.BuildCloudItemUri(drive.Id, e.RelativePath)
                    });
                }
                else if (IncludeFile(e.Name))
                {
                    var media = BuildVideoMedia(drive.Id, e.RelativePath, e.Name, e.ContentLength, "");
                    videos.Add(media);
                }
                else if (IsLyricsFilename(e.Name))
                {
                    lyrics.Add(BuildVideoMedia(drive.Id, e.RelativePath, e.Name, e.ContentLength, ""));
                }
                else if (RemoteMediaRules.IsSubtitleFilename(e.Name))
                {
                    subs.Add((e.Name, e.RelativePath, ""));
                }
                else if (RemoteMediaRules.IsImageFilename(e.Name))
                {
                    string imgUrl = WebDavXmlParser.BuildItemUrl(drive.BaseUrl, e.RelativePath);
                    var imgMedia = BuildVideoMedia(drive.Id, e.RelativePath, e.Name, e.ContentLength, "", imgUrl);
                    string stem = Path.GetFileNameWithoutExtension(e.Name);
                    bool isCoverSidecar = false;
                    if (!string.IsNullOrEmpty(stem))
                    {
                        if (!imagesByStem.ContainsKey(stem)) imagesByStem[stem] = e.RelativePath;
                        if (IsCoverSidecarStem(stem))
                        {
                            isCoverSidecar = true;
                            if (string.IsNullOrEmpty(folderPosterPath))
                            {
                                folderPosterPath = e.RelativePath;
                                folderCoverMedia = imgMedia;
                            }
                        }
                    }
                    if (!lounge && !isCoverSidecar) images.Add(imgMedia);
                }
            }
            for (int i = 0; i < videos.Count; i++)
            {
                string imgRel = CloudDriveRules.TryFindPoster(imagesByStem, videos[i].Title, out var exact)
                    ? exact
                    : ((!truncated && videos.Count == 1 || LoungeRules.IsMusic(videos[i].Title)) ? folderPosterPath : "");
                if (!string.IsNullOrEmpty(imgRel))
                    videos[i].Cover = WebDavXmlParser.BuildItemUrl(drive.BaseUrl, imgRel);
            }
            string dirKey = drive.Id + "|" + rel;
            dirSubtitles[dirKey] = subs;
            dirLyrics[dirKey] = lyrics;
            if (folderCoverMedia != null) dirFolderCover[dirKey] = folderCoverMedia;
            else dirFolderCover.Remove(dirKey);

            // Surface images as comic pages when the folder has no video/audio or has >= 3 non-cover images.
            if (!lounge && images.Count > 0 && (videos.Count == 0 || images.Count >= 3))
            {
                images.Sort((a, b) => LoungeRules.Natural(a.Title ?? "", b.Title ?? ""));
                videos.AddRange(images);
            }
            res.Items.AddRange(folders);
            res.Items.AddRange(videos);
            done?.Invoke(res);
        }

        static async Task<(int code, string body, string err)> RunDavPropfindAsync(string url, CloudDriveEntry drive, string depth, int timeoutSec)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(2, timeoutSec)));
                using var req = new HttpRequestMessage(PropfindMethod, url);
                req.Headers.TryAddWithoutValidation("Depth", depth);
                req.Headers.TryAddWithoutValidation("User-Agent", CloudDriveRules.Open115UserAgent);
                if (drive.AuthMode == RemoteMediaRules.AuthBasic && (!string.IsNullOrEmpty(drive.Username) || !string.IsNullOrEmpty(drive.Secret)))
                    req.Headers.TryAddWithoutValidation("Authorization", CloudDriveRules.BuildBasicAuthHeader(drive.Username, drive.Secret));
                req.Content = new StringContent(WebDavXmlParser.PropfindBody, Encoding.UTF8, "application/xml");

                using var resp = await DavHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                if (resp.Content == null) return (code, "", "");
                if (resp.Content.Headers.ContentLength is long cl && cl > WebDavXmlParser.MaxResponseBytes)
                    return (code, "", "WebDAV 目录响应超过 8 MB 上限");

                using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var ms = new MemoryStream();
                byte[] buf = new byte[16384];
                int total = 0;
                while (true)
                {
                    int n = await stream.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    total += n;
                    if (total > WebDavXmlParser.MaxResponseBytes)
                        return (code, "", "WebDAV 目录响应超过 8 MB 上限");
                    ms.Write(buf, 0, n);
                }
                string body = Encoding.UTF8.GetString(ms.ToArray());
                return (code, body, "");
            }
            catch (TaskCanceledException) { return (0, "", "连接 WebDAV 超时"); }
            catch (HttpRequestException) { return (0, "", "无法连接到 WebDAV 服务器"); }
            catch (Exception ex) { return (0, "", "WebDAV 请求异常：" + ex.GetType().Name); }
        }

        void ResolveWebDav(CloudDriveEntry drive, string itemPath, CatalogMedia media, Action<PlaybackSourceDescriptor> done)
        {
            string url = WebDavXmlParser.BuildItemUrl(drive.BaseUrl, itemPath);
            if (string.IsNullOrEmpty(url))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "WebDAV 播放地址无效", AllowPcRtx3D = false });
                return;
            }
            Dictionary<string, string> headers = null;
            if (drive.AuthMode == RemoteMediaRules.AuthBasic && (!string.IsNullOrEmpty(drive.Username) || !string.IsNullOrEmpty(drive.Secret)))
                headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = CloudDriveRules.BuildBasicAuthHeader(drive.Username, drive.Secret)
                };
            var desc = PlaybackSourceDescriptor.FromSingleUrl(
                media.CanonicalKey, RemoteMediaRules.CloudDriveSourceId, url,
                headers: headers, seekable: true, bypassCache: true, strictOriginHeaders: true);
            if (desc.VideoTrack != null) desc.VideoTrack.HeaderScopeOrigin = drive.BaseUrl;
            desc.AllowPcRtx3D = false;
            desc.AuthVersion = store.AuthVersion;
            desc.Title = media.Title ?? "";
            ApplyVrMetadata(desc, media);
            AttachMatchingSidecarSubtitles(drive, CloudDriveRules.ParentPath(itemPath), media.Title, headers, desc);
            done?.Invoke(desc);
        }

        #endregion

        // Fetch raw rows before filtering. A server page can contain only subtitles or artwork.
        sealed class DirectoryRows
        {
            public readonly List<JToken> Rows = new();
            public string Error = "";
            public JObject Response;
            public int Total;
            public bool HasNext, Truncated;
            public ulong RemainingBytes = WebDavXmlParser.MaxResponseBytes;
        }

        static long ModifiedTime(JToken field)
        {
            if (field is not JValue value) return 0;
            return CloudDriveRules.ModifiedUtcMs(value.Value is DateTime date
                ? date.ToString("O", CultureInfo.InvariantCulture)
                : Convert.ToString(value.Value, CultureInfo.InvariantCulture));
        }

        IEnumerator ReadDirectory(CloudDriveEntry drive, string path, int page, CloudSort sort,
            DirectoryRows listing, Func<bool> cancelled, int timeoutSec = HttpTimeoutSeconds)
        {
            bool is115 = drive.Kind == RemoteMediaRules.Kind115Open;
            bool singlePage = sort == CloudSort.Provider;
            int limit = singlePage ? PageSize : CloudDriveRules.RequestSize;
            int offset = singlePage ? (Math.Max(1, page) - 1) * PageSize : 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int request = 1; ; request++)
            {
                if (cancelled?.Invoke() == true) yield break;
                listing.Response = null;
                if (is115)
                    yield return Request115Page(drive, path, offset, limit, sort, listing, timeoutSec);
                else
                    yield return RequestOpenListPage(drive, path, singlePage ? page : request, limit, listing);
                if (cancelled?.Invoke() == true || !string.IsNullOrEmpty(listing.Error)) yield break;
                var response = listing.Response;
                var batch = response?[is115 ? "data" : "content"];
                var rows = batch as JArray;
                int received = rows?.Count ?? 0;
                var countField = is115 ? response?["count"] : response?["filtered_total"] ?? response?["total"];
                int? reported = int.TryParse(countField?.ToString(), out int count) && count >= 0 ? count : null;
                bool? more = bool.TryParse(response?["has_more"]?.ToString(), out bool flag) ? flag : null;
                if (rows == null && batch?.Type != JTokenType.Null && reported != 0 && more != false)
                {
                    listing.Error = "网盘未返回有效目录";
                    yield break;
                }
                int before = listing.Rows.Count;
                int take = Math.Min(received, singlePage ? limit : CloudDriveRules.MaxDirectoryEntries - offset);
                for (int i = 0; i < take; i++)
                {
                    if (rows[i] is not JObject row) continue;
                    string key = is115 ? (string)row["fid"] : (string)row["name"];
                    if (is115 && string.IsNullOrEmpty(key)) key = (string)row["pc"];
                    if (is115 && string.IsNullOrEmpty(key)) key = (string)row["cid"];
                    if (string.IsNullOrEmpty(key) || !seen.Add(key)) continue;
                    listing.Rows.Add(row);
                }
                offset += received;
                if (!singlePage && request > 1 && reported.HasValue && listing.Total != reported.Value) listing.Truncated = true;
                listing.Total = Math.Max(offset, reported ?? 0);
                listing.HasNext = more ?? (reported.HasValue ? offset < reported.Value : received >= limit);
                if (singlePage) yield break;
                var action = CloudDriveRules.NextBatch(request, offset, received, listing.Rows.Count - before, reported, more);
                listing.Truncated |= action.Incomplete;
                if (!action.Continue) yield break;
            }
        }

        #region OpenList / AList

        IEnumerator ProbeOpenList(CloudDriveEntry drive, int timeoutSec, Action<bool, string> done)
        {
            string jwt = "";
            string authErr = "";
            yield return EnsureOpenListToken(drive, forceLogin: true, timeoutSec, (t, e) => { jwt = t; authErr = e; });
            if (!string.IsNullOrEmpty(authErr)) { done?.Invoke(false, authErr); yield break; }

            var body = new JObject { ["path"] = drive.RootPath, ["page"] = 1, ["per_page"] = 1, ["refresh"] = false };
            JObject resp = null;
            string reqErr = "";
            long code = 0;
            yield return PostJson(drive.BaseUrl + "/api/fs/list", body, jwt, timeoutSec, (j, c, e) => { resp = j; code = c; reqErr = e; });
            if (!string.IsNullOrEmpty(reqErr)) { done?.Invoke(false, reqErr); yield break; }
            int apiCode = (int?)resp?["code"] ?? (int)code;
            if (apiCode == 200) { done?.Invoke(true, ""); yield break; }
            if (apiCode == 401 || apiCode == 403) { done?.Invoke(false, "OpenList 鉴权失败，请检查账号或令牌"); yield break; }
            done?.Invoke(false, (string)resp?["message"] ?? $"OpenList 返回 {apiCode}");
        }

        IEnumerator EnsureOpenListToken(CloudDriveEntry drive, bool forceLogin, int timeoutSec, Action<string, string> done)
        {
            if (drive.AuthMode == RemoteMediaRules.AuthNone) { done?.Invoke("", ""); yield break; }
            if (drive.AuthMode == RemoteMediaRules.AuthToken)
            {
                if (string.IsNullOrEmpty(drive.Secret)) { done?.Invoke("", "缺少 OpenList 访问令牌"); yield break; }
                done?.Invoke(drive.Secret, "");
                yield break;
            }
            if (!forceLogin && openListJwt.TryGetValue(drive.Id, out var cached) && !string.IsNullOrEmpty(cached))
            {
                done?.Invoke(cached, "");
                yield break;
            }
            var body = new JObject { ["username"] = drive.Username ?? "", ["password"] = drive.Secret ?? "" };
            JObject resp = null;
            string err = "";
            long code = 0;
            yield return PostJson(drive.BaseUrl + "/api/auth/login", body, "", timeoutSec, (j, c, e) => { resp = j; code = c; err = e; });
            if (!string.IsNullOrEmpty(err)) { done?.Invoke("", err); yield break; }
            int apiCode = (int?)resp?["code"] ?? (int)code;
            string token = (string)resp?["data"]?["token"] ?? "";
            if (apiCode != 200 || string.IsNullOrEmpty(token))
            {
                done?.Invoke("", (string)resp?["message"] ?? "OpenList 登录失败，请检查用户名密码");
                yield break;
            }
            openListJwt[drive.Id] = token;
            done?.Invoke(token, "");
        }

        IEnumerator RequestOpenListPage(CloudDriveEntry drive, string rel, int page, int limit, DirectoryRows listing)
        {
            string jwt = "";
            string authErr = "";
            yield return EnsureOpenListToken(drive, forceLogin: false, HttpTimeoutSeconds, (t, e) => { jwt = t; authErr = e; });
            if (!string.IsNullOrEmpty(authErr)) { listing.Error = authErr; yield break; }

            var body = new JObject { ["path"] = rel, ["page"] = page, ["per_page"] = limit, ["refresh"] = false };
            JObject resp = null;
            long code = 0;
            string err = "";
            yield return PostJson(drive.BaseUrl + "/api/fs/list", body, jwt, HttpTimeoutSeconds, (j, c, e) => { resp = j; code = c; err = e; }, listing);
            int apiCode = (int?)resp?["code"] ?? (int)code;
            if ((apiCode == 401 || code == 401) && drive.AuthMode == RemoteMediaRules.AuthPassword)
            {
                openListJwt.Remove(drive.Id);
                yield return EnsureOpenListToken(drive, forceLogin: true, HttpTimeoutSeconds, (t, e) => { jwt = t; authErr = e; });
                if (string.IsNullOrEmpty(authErr))
                    yield return PostJson(drive.BaseUrl + "/api/fs/list", body, jwt, HttpTimeoutSeconds, (j, c, e) => { resp = j; code = c; err = e; }, listing);
                apiCode = (int?)resp?["code"] ?? (int)code;
            }
            if (!string.IsNullOrEmpty(err)) listing.Error = err;
            else if (apiCode != 200) listing.Error = (string)resp?["message"] ?? $"OpenList 返回 {apiCode}";
            else listing.Response = resp["data"] as JObject;
        }

        IEnumerator BrowseOpenList(CloudDriveEntry drive, string folderPath, int page, Action<CloudBrowseResult> done,
            CloudSort sort, Func<bool> cancelled)
        {
            string rel = CloudDriveRules.NormalizePath(folderPath);
            var listing = new DirectoryRows();
            yield return ReadDirectory(drive, rel, page, sort, listing, cancelled);
            if (cancelled?.Invoke() == true) yield break;
            if (!string.IsNullOrEmpty(listing.Error)) { done?.Invoke(new CloudBrowseResult { Error = listing.Error }); yield break; }
            var content = listing.Rows;
            int total = listing.Truncated ? Math.Max(listing.Total, content.Count + 1) : listing.Total;
            var res = new CloudBrowseResult { Page = page, Total = total, HasNext = listing.HasNext, Truncated = listing.Truncated };
            var folders = new List<CatalogMedia>();
            var videos = new List<CatalogMedia>();
            var images = new List<CatalogMedia>();
            var lyrics = new List<CatalogMedia>();
            var subs = new List<(string Name, string ItemId, string Sign)>();
            var imagesByStem = new Dictionary<string, (string Path, string Sign)>(StringComparer.OrdinalIgnoreCase);
            string folderPosterUrl = "";
            CatalogMedia folderCoverMedia = null;
            if (content != null)
            {
                for (int i = 0; i < content.Count; i++)
                {
                    if (content[i] is not JObject row) continue;
                    string name = ((string)row["name"] ?? "").Trim();
                    if (name.Length == 0) continue;
                    bool isDir = (bool?)row["is_dir"] == true;
                    string childPath = CloudDriveRules.JoinPath(rel, name);
                    long modified = ModifiedTime(row["modified"]);
                    if (modified > 0) res.Modified[childPath] = modified;
                    string sign = (string)row["sign"] ?? "";
                    long size = (long?)row["size"] ?? 0L;
                    if (isDir)
                    {
                        folders.Add(new CatalogMedia
                        {
                            Source = RemoteMediaRules.CloudDriveSourceId,
                            Group = RemoteMediaRules.CloudDriveFolderGroup,
                            Value = childPath,
                            Title = name,
                            Uri = RemoteMediaRules.BuildCloudItemUri(drive.Id, childPath)
                        });
                    }
                    else if (IncludeFile(name))
                    {
                        string thumb = CloudDriveRules.ThumbnailUrl((string)row["thumb"], drive.BaseUrl);
                        videos.Add(BuildVideoMedia(drive.Id, childPath, name, size, sign, thumb));
                    }
                    else if (IsLyricsFilename(name))
                    {
                        lyrics.Add(BuildVideoMedia(drive.Id, childPath, name, size, sign));
                    }
                    else if (RemoteMediaRules.IsSubtitleFilename(name))
                    {
                        subs.Add((name, childPath, sign));
                    }
                    else if (RemoteMediaRules.IsImageFilename(name))
                    {
                        string thumb = CloudDriveRules.ThumbnailUrl((string)row["thumb"], drive.BaseUrl);
                        if (string.IsNullOrEmpty(thumb))
                            thumb = CloudDriveRules.BuildOpenListDownloadUrl(drive.BaseUrl, childPath, sign);
                        var imgMedia = BuildVideoMedia(drive.Id, childPath, name, size, sign, thumb);
                        string stem = Path.GetFileNameWithoutExtension(name);
                        bool isCoverSidecar = false;
                        if (!string.IsNullOrEmpty(stem))
                        {
                            if (!imagesByStem.ContainsKey(stem)) imagesByStem[stem] = (childPath, sign);
                            if (IsCoverSidecarStem(stem))
                            {
                                isCoverSidecar = true;
                                if (string.IsNullOrEmpty(folderPosterUrl))
                                {
                                    folderPosterUrl = CloudDriveRules.BuildOpenListDownloadUrl(drive.BaseUrl, childPath, sign);
                                    folderCoverMedia = imgMedia;
                                }
                            }
                        }
                        if (!lounge && !isCoverSidecar) images.Add(imgMedia);
                    }
                }
            }
            for (int i = 0; i < videos.Count; i++)
            {
                string poster = "";
                if (CloudDriveRules.TryFindPoster(imagesByStem, videos[i].Title, out var img))
                    poster = CloudDriveRules.BuildOpenListDownloadUrl(drive.BaseUrl, img.Path, img.Sign);
                else if ((videos.Count == 1 && total == content?.Count) || LoungeRules.IsMusic(videos[i].Title))
                    poster = folderPosterUrl;
                if (string.IsNullOrEmpty(videos[i].Cover)) videos[i].Cover = poster;
                else if (poster != videos[i].Cover) videos[i].CloudPoster = poster;
            }
            string dirKey = drive.Id + "|" + rel;
            dirSubtitles[dirKey] = subs;
            dirLyrics[dirKey] = lyrics;
            if (folderCoverMedia != null) dirFolderCover[dirKey] = folderCoverMedia;
            else dirFolderCover.Remove(dirKey);
            if (!lounge && images.Count > 0 && (videos.Count == 0 || images.Count >= 3))
            {
                images.Sort((a, b) => LoungeRules.Natural(a.Title ?? "", b.Title ?? ""));
                videos.AddRange(images);
            }
            res.Items.AddRange(folders);
            res.Items.AddRange(videos);
            done?.Invoke(res);
        }

        IEnumerator ResolveOpenList(CloudDriveEntry drive, string itemPath, CatalogMedia media, bool forceRefresh, Action<PlaybackSourceDescriptor> done)
        {
            string jwt = "";
            string authErr = "";
            yield return EnsureOpenListToken(drive, forceLogin: forceRefresh, HttpTimeoutSeconds, (t, e) => { jwt = t; authErr = e; });
            if (!string.IsNullOrEmpty(authErr))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = authErr, AllowPcRtx3D = false });
                yield break;
            }
            var body = new JObject { ["path"] = CloudDriveRules.NormalizePath(itemPath) };
            JObject resp = null;
            long code = 0;
            string err = "";
            yield return PostJson(drive.BaseUrl + "/api/fs/get", body, jwt, HttpTimeoutSeconds, (j, c, e) => { resp = j; code = c; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = err, AllowPcRtx3D = false });
                yield break;
            }
            int apiCode = (int?)resp?["code"] ?? (int)code;
            if (apiCode != 200)
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = (string)resp?["message"] ?? $"OpenList 获取直链失败 ({apiCode})", AllowPcRtx3D = false });
                yield break;
            }
            var data = resp["data"] as JObject;
            string rawUrl = ((string)data?["raw_url"] ?? "").Trim();
            string sign = (string)data?["sign"] ?? "";
            string playUrl = !string.IsNullOrEmpty(rawUrl)
                ? rawUrl
                : CloudDriveRules.BuildOpenListDownloadUrl(drive.BaseUrl, itemPath, sign);
            if (string.IsNullOrEmpty(playUrl))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "OpenList 未返回有效播放地址", AllowPcRtx3D = false });
                yield break;
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (data?["header"] is JObject hdrObj)
            {
                foreach (var prop in hdrObj.Properties())
                    if (prop.Value != null) headers[prop.Name] = prop.Value.ToString();
            }
            var desc = PlaybackSourceDescriptor.FromSingleUrl(
                media.CanonicalKey, RemoteMediaRules.CloudDriveSourceId, playUrl,
                headers: headers.Count > 0 ? headers : null, seekable: true, bypassCache: true, strictOriginHeaders: true);
            desc.AllowPcRtx3D = false;
            desc.AuthVersion = store.AuthVersion;
            desc.Title = media.Title ?? "";
            ApplyVrMetadata(desc, media);
            AttachMatchingSidecarSubtitles(drive, CloudDriveRules.ParentPath(itemPath), media.Title, null, desc);
            done?.Invoke(desc);
        }

        #endregion

        #region 115 Open Platform (OAuth2 PKCE)

        static Token115 Parse115Token(string secret)
        {
            if (string.IsNullOrWhiteSpace(secret)) return null;
            try
            {
                var tok = JsonConvert.DeserializeObject<Token115>(secret);
                return tok != null && (!string.IsNullOrEmpty(tok.access_token) || !string.IsNullOrEmpty(tok.refresh_token)) ? tok : null;
            }
            catch (JsonException) { return null; }
        }

        public IEnumerator Start115QrLogin(string clientId, Action<Cloud115QrSession, string> done)
        {
            string cid = (clientId ?? "").Trim();
            if (cid.Length == 0) cid = CloudDriveStore.GetDefault115ClientId();
            if (cid.Length == 0)
            {
                done?.Invoke(null, "未配置 115 开放平台 client_id。请先填写自有 client_id，或通过 OpenList / CloudDrive2 WebDAV 挂载 115。");
                yield break;
            }
            CloudDriveRules.GeneratePkcePair(out string verifier, out string challenge);
            var form = new WWWForm();
            form.AddField("client_id", cid);
            form.AddField("code_challenge", challenge);
            form.AddField("code_challenge_method", "sha256");

            using var req = UnityWebRequest.Post(CloudDriveRules.Open115AuthBase + "/open/authDeviceCode", form);
            req.timeout = HttpTimeoutSeconds;
            req.redirectLimit = 0;
            req.SetRequestHeader("User-Agent", CloudDriveRules.Open115UserAgent);
            yield return req.SendWebRequest();
            if (req.result != UnityWebRequest.Result.Success)
            {
                done?.Invoke(null, "请求 115 授权二维码失败，请检查网络");
                yield break;
            }
            try
            {
                var obj = JObject.Parse(req.downloadHandler.text ?? "");
                var data = obj["data"] as JObject;
                string uid = (string)data?["uid"] ?? "";
                long time = (long?)data?["time"] ?? 0L;
                string sign = (string)data?["sign"] ?? "";
                string qr = (string)data?["qrcode"] ?? "";
                if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(qr))
                {
                    done?.Invoke(null, (string)obj["message"] ?? (string)obj["error"] ?? "115 未返回二维码，请检查 client_id");
                    yield break;
                }
                done?.Invoke(new Cloud115QrSession
                {
                    ClientId = cid,
                    Verifier = verifier,
                    Uid = uid,
                    Time = time,
                    Sign = sign,
                    QrCode = qr
                }, "");
            }
            catch (JsonException)
            {
                done?.Invoke(null, "115 授权响应格式无效");
            }
        }

        public IEnumerator Poll115QrLogin(Cloud115QrSession session, Action<string, string> done)
        {
            if (session == null) { done?.Invoke("error", "会话无效"); yield break; }
            string url = $"{CloudDriveRules.Open115QrStatusBase}/get/status/?uid={Uri.EscapeDataString(session.Uid)}&time={session.Time.ToString(CultureInfo.InvariantCulture)}&sign={Uri.EscapeDataString(session.Sign)}";
            using var req = UnityWebRequest.Get(url);
            req.timeout = 20;
            req.redirectLimit = 0;
            req.SetRequestHeader("User-Agent", CloudDriveRules.Open115UserAgent);
            yield return req.SendWebRequest();
            if (req.result != UnityWebRequest.Result.Success)
            {
                done?.Invoke("waiting", "");
                yield break;
            }
            try
            {
                var obj = JObject.Parse(req.downloadHandler.text ?? "");
                int st = (int?)obj["data"]?["status"] ?? 0;
                if (st == 1) done?.Invoke("scanned", "已扫码，请在 115 App 确认授权");
                else if (st == 2) done?.Invoke("confirmed", "已确认授权");
                else if (st == -1) done?.Invoke("expired", "二维码已过期");
                else if (st == -2) done?.Invoke("canceled", "已取消登录");
                else done?.Invoke("waiting", "");
            }
            catch (JsonException) { done?.Invoke("waiting", ""); }
        }

        public IEnumerator Exchange115DeviceCode(Cloud115QrSession session, Action<string, string> done)
        {
            var form = new WWWForm();
            form.AddField("uid", session.Uid);
            form.AddField("code_verifier", session.Verifier);
            using var req = UnityWebRequest.Post(CloudDriveRules.Open115AuthBase + "/open/deviceCodeToToken", form);
            req.timeout = HttpTimeoutSeconds;
            req.redirectLimit = 0;
            req.SetRequestHeader("User-Agent", CloudDriveRules.Open115UserAgent);
            yield return req.SendWebRequest();
            if (req.result != UnityWebRequest.Result.Success)
            {
                done?.Invoke("", "换取 115 令牌失败");
                yield break;
            }
            string secretJson = ParseTokenResponse(req.downloadHandler.text, out string err);
            done?.Invoke(secretJson, err);
        }

        static string ParseTokenResponse(string body, out string error)
        {
            error = "";
            try
            {
                var obj = JObject.Parse(body ?? "");
                var data = obj["data"] as JObject ?? obj;
                string access = (string)data["access_token"] ?? "";
                string refresh = (string)data["refresh_token"] ?? "";
                long expiresIn = (long?)data["expires_in"] ?? 7200L;
                if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh))
                {
                    error = (string)obj["message"] ?? (string)obj["error"] ?? "115 未返回有效令牌";
                    return "";
                }
                var tok = new Token115
                {
                    access_token = access,
                    refresh_token = refresh,
                    expires_at = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Max(60L, expiresIn - 120L)
                };
                return JsonConvert.SerializeObject(tok, Formatting.None);
            }
            catch (JsonException)
            {
                error = "115 令牌响应格式无效";
                return "";
            }
        }

        IEnumerator Ensure115AccessToken(CloudDriveEntry drive, bool forceRefresh, Action<string, string> done)
        {
            var tok = Parse115Token(drive.Secret);
            if (tok == null)
            {
                done?.Invoke("", "115 尚未登录，请在「管理网盘」中扫码授权");
                yield break;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!forceRefresh && !string.IsNullOrEmpty(tok.access_token) && now < tok.expires_at)
            {
                done?.Invoke(tok.access_token, "");
                yield break;
            }
            bool ok = false;
            string err = "";
            yield return Refresh115TokenSerialized(drive, (r, e) => { ok = r; err = e; });
            if (!ok) { done?.Invoke("", err); yield break; }
            var updated = Parse115Token(store.FindById(drive.Id)?.Secret ?? drive.Secret);
            done?.Invoke(updated?.access_token ?? "", updated == null ? "115 刷新令牌无效" : "");
        }

        IEnumerator Refresh115TokenSerialized(CloudDriveEntry drive, Action<bool, string> done)
        {
            if (refreshing115.TryGetValue(drive.Id, out bool busy) && busy)
            {
                while (refreshing115.TryGetValue(drive.Id, out busy) && busy) yield return null;
                done?.Invoke(lastRefresh115Ok.TryGetValue(drive.Id, out var r) && r,
                    lastRefresh115Err.TryGetValue(drive.Id, out var e) ? e : "刷新失败");
                yield break;
            }
            refreshing115[drive.Id] = true;
            bool ok = false;
            string err = "";
            try
            {
                var tok = Parse115Token(store.FindById(drive.Id)?.Secret ?? drive.Secret);
                if (tok == null || string.IsNullOrEmpty(tok.refresh_token))
                {
                    err = "115 登录已失效，请重新扫码授权";
                }
                else
                {
                    var form = new WWWForm();
                    form.AddField("refresh_token", tok.refresh_token);
                    using var req = UnityWebRequest.Post(CloudDriveRules.Open115AuthBase + "/open/refreshToken", form);
                    req.timeout = HttpTimeoutSeconds;
                    req.redirectLimit = 0;
                    req.SetRequestHeader("User-Agent", CloudDriveRules.Open115UserAgent);
                    yield return req.SendWebRequest();
                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        err = "刷新 115 登录态失败，请检查网络或重新扫码";
                    }
                    else
                    {
                        string nextSecret = ParseTokenResponse(req.downloadHandler.text, out err);
                        if (!string.IsNullOrEmpty(nextSecret))
                        {
                            ok = store.UpdateRuntimeSecret(drive.Id, nextSecret);
                            if (!ok) err = "密钥库暂不可用，无法保存刷新后的 115 令牌";
                        }
                    }
                }
            }
            finally
            {
                lastRefresh115Ok[drive.Id] = ok;
                lastRefresh115Err[drive.Id] = err;
                refreshing115[drive.Id] = false;
            }
            done?.Invoke(ok, err);
        }

        IEnumerator Request115Page(CloudDriveEntry drive, string folderCid, int offset, int limit, CloudSort sort,
            DirectoryRows listing, int timeoutSec)
        {
            string token = "";
            string authErr = "";
            yield return Ensure115AccessToken(drive, forceRefresh: false, (t, e) => { token = t; authErr = e; });
            if (!string.IsNullOrEmpty(authErr)) { listing.Error = authErr; yield break; }

            string url = $"{CloudDriveRules.Open115ApiBase}/open/ufile/files?cid={Uri.EscapeDataString(folderCid)}&limit={limit}&offset={offset}&show_dir=1"
                         + CloudDriveRules.SortQuery115(sort);

            JObject resp = null;
            long code = 0;
            string err = "";
            for (int attempt = 0; attempt < 2; attempt++)
            {
                yield return Get115Json(url, token, timeoutSec, (j, c, e) => { resp = j; code = c; err = e; }, listing);
                if (code == 401 && attempt == 0)
                {
                    yield return Ensure115AccessToken(drive, forceRefresh: true, (t, e) => { token = t; authErr = e; });
                    if (!string.IsNullOrEmpty(authErr)) { listing.Error = authErr; yield break; }
                    continue;
                }
                if (code == 429 && attempt == 0)
                {
                    yield return new WaitForSecondsRealtime(CloudDriveRules.ComputeBackoffSeconds(attempt));
                    continue;
                }
                break;
            }
            if (!string.IsNullOrEmpty(err)) listing.Error = err;
            else if (code == 429) listing.Error = "115 请求过于频繁，请稍后再试";
            else if ((bool?)resp?["state"] != true) listing.Error = (string)resp?["message"] ?? "读取 115 目录失败";
            else listing.Response = resp;
        }

        IEnumerator Browse115(CloudDriveEntry drive, string cid, int page, Action<CloudBrowseResult> done,
            int timeoutSec = HttpTimeoutSeconds, CloudSort sort = CloudSort.Provider, Func<bool> cancelled = null)
        {
            string folderCid = string.IsNullOrWhiteSpace(cid) ? "0" : cid.Trim();
            var listing = new DirectoryRows();
            yield return ReadDirectory(drive, folderCid, page, sort, listing, cancelled, timeoutSec);
            if (cancelled?.Invoke() == true) yield break;
            if (!string.IsNullOrEmpty(listing.Error)) { done?.Invoke(new CloudBrowseResult { Error = listing.Error }); yield break; }
            var data = listing.Rows;
            int total = listing.Truncated ? Math.Max(listing.Total, data.Count + 1) : listing.Total;
            var res = new CloudBrowseResult { Page = page, Total = total, HasNext = listing.HasNext, Truncated = listing.Truncated };
            var folders = new List<CatalogMedia>();
            var videos = new List<CatalogMedia>();
            var images = new List<CatalogMedia>();
            var lyrics = new List<CatalogMedia>();
            CatalogMedia folderCoverMedia = null;
            if (data != null)
            {
                for (int i = 0; i < data.Count; i++)
                {
                    if (data[i] is not JObject row) continue;
                    string name = ((string)row["fn"] ?? (string)row["n"] ?? "").Trim();
                    if (name.Length == 0) continue;
                    string fc = (string)row["fc"] ?? "";
                    bool isDir = fc == "0" || string.IsNullOrEmpty((string)row["pc"]);
                    string value = isDir ? (string)row["fid"] ?? (string)row["cid"] : (string)row["pc"];
                    long modified = ModifiedTime(row["upt"]);
                    if (modified == 0) modified = ModifiedTime(row["uet"]);
                    if (modified > 0 && !string.IsNullOrEmpty(value)) res.Modified[value] = modified;
                    if (isDir)
                    {
                        string id = (string)row["fid"] ?? (string)row["cid"] ?? "";
                        if (string.IsNullOrEmpty(id)) continue;
                        folders.Add(new CatalogMedia
                        {
                            Source = RemoteMediaRules.CloudDriveSourceId,
                            Group = RemoteMediaRules.CloudDriveFolderGroup,
                            Value = id,
                            Title = name,
                            Uri = RemoteMediaRules.BuildCloudItemUri(drive.Id, id)
                        });
                    }
                    else if (IncludeFile(name))
                    {
                        string pickCode = (string)row["pc"] ?? "";
                        if (string.IsNullOrEmpty(pickCode)) continue;
                        long size = (long?)row["fs"] ?? (long?)row["s"] ?? 0L;
                        string thumb = CloudDriveRules.ThumbnailUrl((string)row["thumb"]);
                        string alternate = CloudDriveRules.ThumbnailUrl((string)row["u"]);
                        var video = BuildVideoMedia(drive.Id, pickCode, name, size, "", thumb.Length > 0 ? thumb : alternate);
                        if (alternate != video.Cover) video.CloudPoster = alternate;
                        videos.Add(video);
                    }
                    else if (IsLyricsFilename(name))
                    {
                        string pickCode = (string)row["pc"] ?? "";
                        if (string.IsNullOrEmpty(pickCode)) continue;
                        long size = (long?)row["fs"] ?? (long?)row["s"] ?? 0L;
                        lyrics.Add(BuildVideoMedia(drive.Id, pickCode, name, size, ""));
                    }
                    else if (RemoteMediaRules.IsImageFilename(name))
                    {
                        string pickCode = (string)row["pc"] ?? "";
                        if (string.IsNullOrEmpty(pickCode)) continue;
                        long size = (long?)row["fs"] ?? (long?)row["s"] ?? 0L;
                        string thumb = CloudDriveRules.ThumbnailUrl((string)row["thumb"]);
                        if (thumb.Length == 0) thumb = CloudDriveRules.ThumbnailUrl((string)row["u"]);
                        var imgMedia = BuildVideoMedia(drive.Id, pickCode, name, size, "", thumb);
                        string stem = Path.GetFileNameWithoutExtension(name);
                        bool isCoverSidecar = !string.IsNullOrEmpty(stem) && IsCoverSidecarStem(stem);
                        if (isCoverSidecar && folderCoverMedia == null) folderCoverMedia = imgMedia;
                        if (!lounge && !isCoverSidecar) images.Add(imgMedia);
                    }
                }
            }
            string dirKey = drive.Id + "|" + folderCid;
            dirLyrics[dirKey] = lyrics;
            if (folderCoverMedia != null) dirFolderCover[dirKey] = folderCoverMedia;
            else dirFolderCover.Remove(dirKey);
            if (!lounge && images.Count > 0 && (videos.Count == 0 || images.Count >= 3))
            {
                images.Sort((a, b) => LoungeRules.Natural(a.Title ?? "", b.Title ?? ""));
                videos.AddRange(images);
            }
            res.Items.AddRange(folders);
            res.Items.AddRange(videos);
            done?.Invoke(res);
        }

        IEnumerator Resolve115(CloudDriveEntry drive, string pickCode, CatalogMedia media, bool forceRefresh, Action<PlaybackSourceDescriptor> done)
        {
            string token = "";
            string authErr = "";
            yield return Ensure115AccessToken(drive, forceRefresh: forceRefresh, (t, e) => { token = t; authErr = e; });
            if (!string.IsNullOrEmpty(authErr))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = authErr, AllowPcRtx3D = false });
                yield break;
            }
            string url = CloudDriveRules.Open115ApiBase + "/open/ufile/downurl";
            string body = "pick_code=" + Uri.EscapeDataString(pickCode);
            JObject resp = null;
            long code = 0;
            string err = "";
            for (int attempt = 0; attempt < 2; attempt++)
            {
                yield return Post115Form(url, body, token, HttpTimeoutSeconds, (j, c, e) => { resp = j; code = c; err = e; });
                if (code == 401 && attempt == 0)
                {
                    yield return Ensure115AccessToken(drive, forceRefresh: true, (t, e) => { token = t; authErr = e; });
                    if (!string.IsNullOrEmpty(authErr))
                    {
                        done?.Invoke(new PlaybackSourceDescriptor { Error = authErr, AllowPcRtx3D = false });
                        yield break;
                    }
                    continue;
                }
                if (code == 429 && attempt == 0)
                {
                    yield return new WaitForSecondsRealtime(CloudDriveRules.ComputeBackoffSeconds(attempt));
                    continue;
                }
                break;
            }
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = err, AllowPcRtx3D = false });
                yield break;
            }
            if (code == 429)
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "115 获取直链过于频繁，请稍后再试", AllowPcRtx3D = false });
                yield break;
            }
            string downUrl = Extract115DownUrl(resp);
            if (string.IsNullOrEmpty(downUrl))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = (string)resp?["message"] ?? "115 未返回有效直链", AllowPcRtx3D = false });
                yield break;
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = CloudDriveRules.Open115UserAgent
            };
            var desc = PlaybackSourceDescriptor.FromSingleUrl(
                media.CanonicalKey, RemoteMediaRules.CloudDriveSourceId, downUrl,
                headers: headers, seekable: true, bypassCache: true, strictOriginHeaders: true);
            desc.AllowPcRtx3D = false;
            desc.AuthVersion = store.AuthVersion;
            desc.Title = media.Title ?? "";
            ApplyVrMetadata(desc, media);
            done?.Invoke(desc);
        }

        static string Extract115DownUrl(JObject resp)
        {
            if (resp == null || (bool?)resp["state"] != true) return "";
            var data = resp["data"] as JObject;
            if (data == null) return "";
            foreach (var prop in data.Properties())
            {
                if (prop.Value is JObject fileObj)
                {
                    var u = fileObj["url"];
                    if (u is JObject uObj)
                    {
                        string s = (string)uObj["url"] ?? "";
                        if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
                    }
                    else if (u != null && u.Type == JTokenType.String)
                    {
                        string s = (string)u ?? "";
                        if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
                    }
                }
            }
            return "";
        }

        static IEnumerator Get115Json(string url, string token, int timeoutSec, Action<JObject, long, string> done, DirectoryRows listing)
        {
            using var req = UnityWebRequest.Get(url);
            req.timeout = timeoutSec;
            req.redirectLimit = 0;
            req.SetRequestHeader("Authorization", "Bearer " + token);
            req.SetRequestHeader("User-Agent", CloudDriveRules.Open115UserAgent);
            yield return SendDirectoryRequest(req, listing);
            if (!string.IsNullOrEmpty(listing.Error)) { done(null, 0, listing.Error); yield break; }
            long code = req.responseCode;
            if (req.result == UnityWebRequest.Result.ConnectionError || req.result == UnityWebRequest.Result.DataProcessingError)
            {
                done?.Invoke(null, code, "连接 115 失败，请检查网络");
                yield break;
            }
            try { done?.Invoke(JObject.Parse(req.downloadHandler.text ?? ""), code, ""); }
            catch (JsonException) { done?.Invoke(null, code, code == 401 ? "" : $"115 返回异常 (HTTP {code})"); }
        }

        static IEnumerator Post115Form(string url, string formBody, string token, int timeoutSec, Action<JObject, long, string> done)
        {
            using var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST);
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(formBody));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.timeout = timeoutSec;
            req.redirectLimit = 0;
            req.SetRequestHeader("Content-Type", "application/x-www-form-urlencoded");
            req.SetRequestHeader("Authorization", "Bearer " + token);
            req.SetRequestHeader("User-Agent", CloudDriveRules.Open115UserAgent);
            yield return req.SendWebRequest();
            long code = req.responseCode;
            if (req.result == UnityWebRequest.Result.ConnectionError || req.result == UnityWebRequest.Result.DataProcessingError)
            {
                done?.Invoke(null, code, "连接 115 失败，请检查网络");
                yield break;
            }
            try { done?.Invoke(JObject.Parse(req.downloadHandler.text ?? ""), code, ""); }
            catch (JsonException) { done?.Invoke(null, code, code == 401 ? "" : $"115 返回异常 (HTTP {code})"); }
        }

        #endregion

        #region Shared helpers

        CatalogMedia BuildVideoMedia(string driveId, string itemId, string name, long size, string sign, string coverUrl = "")
        {
            string uri = RemoteMediaRules.BuildCloudItemUri(driveId, itemId);
            itemMeta[uri] = new CachedMediaMeta { DriveId = driveId, ItemId = itemId, Name = name, Sign = sign, FileBytes = size };
            bool vrOr3D = RemoteMediaRules.TryDetectVrAndStereoFromFilename(name, out string proj, out string layout);
            var media = new CatalogMedia
            {
                Source = RemoteMediaRules.CloudDriveSourceId,
                Uri = uri,
                Value = itemId,
                Title = name,
                Cover = coverUrl ?? "",
                FileBytes = size,
                Projection = proj,
                Layout = layout,
                Native = vrOr3D && (layout == "sbs" || layout == "tb")
            };
            if (!lounge && RemoteMediaRules.IsVideoFilename(name))
            {
                media.CloudAuthVersion = store.AuthVersion;
                var drive = store.FindById(driveId);
                if (drive?.Kind == RemoteMediaRules.KindWebDav)
                    media.CloudVideoUrl = WebDavXmlParser.BuildItemUrl(drive.BaseUrl, itemId);
                else if (drive?.Kind == RemoteMediaRules.KindOpenList)
                    media.CloudVideoUrl = CloudDriveRules.BuildOpenListDownloadUrl(drive.BaseUrl, itemId, sign);
            }
            return media;
        }

        static void ApplyVrMetadata(PlaybackSourceDescriptor desc, CatalogMedia media)
        {
            if (desc == null || media == null) return;
            if (!string.IsNullOrEmpty(media.Projection) && media.Projection != "flat")
                desc.ViewType = media.Projection;
            if (!string.IsNullOrEmpty(media.Layout) && media.Layout != "mono")
                desc.StereoMode = media.Layout;
        }

        void AttachMatchingSidecarSubtitles(CloudDriveEntry drive, string parentPath, string videoName, Dictionary<string, string> headers, PlaybackSourceDescriptor desc)
        {
            if (drive == null || string.IsNullOrEmpty(videoName) || desc == null) return;
            if (!dirSubtitles.TryGetValue(drive.Id + "|" + CloudDriveRules.NormalizePath(parentPath), out var subs) || subs.Count == 0)
                return;
            string stem = Path.GetFileNameWithoutExtension(videoName);
            if (string.IsNullOrEmpty(stem)) return;
            for (int i = 0; i < subs.Count; i++)
            {
                var s = subs[i];
                if (!s.Name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
                string subUrl = drive.Kind == RemoteMediaRules.KindWebDav
                    ? WebDavXmlParser.BuildItemUrl(drive.BaseUrl, s.ItemId)
                    : (drive.Kind == RemoteMediaRules.KindOpenList ? CloudDriveRules.BuildOpenListDownloadUrl(drive.BaseUrl, s.ItemId, s.Sign) : "");
                if (string.IsNullOrEmpty(subUrl)) continue;
                var spec = new ExternalSubtitleSpec
                {
                    Uri = subUrl,
                    Label = s.Name,
                    MimeType = EmbyRules.InferSubtitleMimeType(RemoteMediaRules.ExtractExtension(s.Name))
                };
                if (headers != null)
                    foreach (var kv in headers) spec.Headers[kv.Key] = kv.Value;
                desc.ExternalSubtitles.Add(spec);
            }
        }

        static IEnumerator SendDirectoryRequest(UnityWebRequest req, DirectoryRows listing)
        {
            var operation = req.SendWebRequest();
            while (!operation.isDone && req.downloadedBytes <= listing.RemainingBytes) yield return null;
            if (req.downloadedBytes > listing.RemainingBytes)
            {
                if (!operation.isDone) req.Abort();
                listing.Error = "目录响应超过 8 MiB 上限，请切换到服务分页";
                yield break;
            }
            listing.RemainingBytes -= req.downloadedBytes;
        }

        static IEnumerator PostJson(string url, JObject body, string authHeader, int timeoutSec, Action<JObject, long, string> done,
            DirectoryRows listing = null)
        {
            using var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST);
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body?.ToString(Formatting.None) ?? "{}"));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.timeout = timeoutSec;
            req.redirectLimit = 0;
            req.SetRequestHeader("Content-Type", "application/json");
            if (!string.IsNullOrEmpty(authHeader)) req.SetRequestHeader("Authorization", authHeader);
            if (listing == null) yield return req.SendWebRequest();
            else
            {
                yield return SendDirectoryRequest(req, listing);
                if (!string.IsNullOrEmpty(listing.Error)) { done(null, 0, listing.Error); yield break; }
            }
            long code = req.responseCode;
            if (req.result == UnityWebRequest.Result.ConnectionError || req.result == UnityWebRequest.Result.DataProcessingError)
            {
                done?.Invoke(null, code, "无法连接到服务器，请检查地址与网络");
                yield break;
            }
            if (code >= 300 && code < 400)
            {
                done?.Invoke(null, code, "服务器返回重定向，请检查配置地址（如 HTTPS 或子路径）");
                yield break;
            }
            try { done?.Invoke(JObject.Parse(req.downloadHandler.text ?? ""), code, ""); }
            catch (JsonException) { done?.Invoke(null, code, $"服务器返回 HTTP {code}"); }
        }

        #endregion
    }
}
