using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    internal sealed class EmbyLibraryView
    {
        public string Id = "";
        public string Name = "";
        public string CollectionType = "";
    }

    internal sealed class EmbyMediaSourceInfo
    {
        public string Id = "";
        public string Name = "";
        public string Container = "";
        public bool SupportsDirectPlay;
        public bool SupportsDirectStream;
        public bool SupportsTranscoding;
        public string DirectStreamUrl = "";
        public string TranscodingUrl = "";
        public string ETag = "";
        public readonly List<ExternalSubtitleSpec> Subtitles = new();
    }

    internal sealed class EmbyEpisodeInfo
    {
        public string Id = "";
        public string Name = "";
        public int IndexNumber;
        public int IndexNumberEnd;
        public int SeasonNumber;
        public double DurationSeconds;
        public double ResumeSeconds;
        public string CoverUrl = "";
    }

    internal sealed class EmbyEpisodeContext
    {
        public string SeriesName = "";
        public readonly List<EmbyEpisodeInfo> Episodes = new();
    }

    internal sealed class EmbySeasonInfo
    {
        public string Id = "";
        public string Name = "";
        public int IndexNumber;
    }

    internal sealed class EmbyItemDetail
    {
        public string ServerId = "";
        public string Id = "";
        public string Name = "";
        public string Type = ""; // Movie | Series | Episode | Video
        public string SeriesId = "";
        public string SeasonId = "";
        public string SeriesName = "";
        public string Overview = "";
        public int Year;
        public float Rating;
        public double DurationSeconds;
        public double ResumeSeconds;
        public string CoverUrl = "";
        public string Video3DFormat = "";
        public readonly List<EmbyMediaSourceInfo> Sources = new();
        public readonly List<EmbySeasonInfo> Seasons = new();
    }

    internal sealed class EmbyAuthResult
    {
        public bool Ok;
        public string AccessToken = "";
        public string UserId = "";
        public string DetectedKind = RemoteMediaRules.KindEmby;
        public string ServerName = "";
        public string Error = "";
    }

    /// <summary>
    /// Native Emby REST client with baseline Jellyfin compatibility.
    /// All authenticated UnityWebRequests disable automatic redirects (redirectLimit = 0).
    /// </summary>
    internal sealed class EmbyClient
    {
        const int PageSize = 48;
        const int HttpTimeoutSeconds = 12;

        readonly EmbyStore store;
        readonly Dictionary<string, (string ServerId, string ItemId, string Type, string SeriesId, string SeasonId, string SeriesName)> itemIndex = new(StringComparer.Ordinal);
        readonly Dictionary<string, (string MediaSourceId, bool ForceTranscode)> pendingPlayOptions = new(StringComparer.Ordinal);
        readonly Dictionary<string, EmbyEpisodeContext> episodeContexts = new(StringComparer.Ordinal);

        public EmbyClient(EmbyStore store)
        {
            this.store = store;
        }

        public void RegisterEpisodeContext(string serverId, string seriesName, List<EmbyEpisodeInfo> episodes)
        {
            if (string.IsNullOrEmpty(serverId) || episodes == null || episodes.Count == 0) return;
            if (episodeContexts.Count > 4000) episodeContexts.Clear();
            var ctx = new EmbyEpisodeContext { SeriesName = seriesName ?? "" };
            ctx.Episodes.AddRange(episodes);
            for (int i = 0; i < episodes.Count; i++)
            {
                string eid = episodes[i]?.Id ?? "";
                if (!string.IsNullOrEmpty(eid))
                    episodeContexts[RemoteMediaRules.BuildEmbyItemUri(serverId, eid)] = ctx;
            }
        }

        public void SetPendingPlayOption(string uri, string mediaSourceId, bool forceTranscode)
        {
            if (string.IsNullOrEmpty(uri)) return;
            pendingPlayOptions[uri] = (mediaSourceId ?? "", forceTranscode);
        }

        public string GetItemType(string uri) =>
            !string.IsNullOrEmpty(uri) && itemIndex.TryGetValue(uri, out var info) ? info.Type : "";

        public bool TryGetEpisodeSeriesInfo(string uri, out string seriesId, out string seasonId, out string seriesName)
        {
            seriesId = "";
            seasonId = "";
            seriesName = "";
            if (string.IsNullOrEmpty(uri) || !itemIndex.TryGetValue(uri, out var info) || info.Type != "Episode")
                return false;
            seriesId = info.SeriesId ?? "";
            seasonId = info.SeasonId ?? "";
            seriesName = info.SeriesName ?? "";
            return !string.IsNullOrEmpty(seriesId);
        }

        public bool TryGetImageRequestAuth(string url, out string headerName, out string headerValue, out bool matched)
        {
            headerName = "";
            headerValue = "";
            matched = false;
            var server = RemoteMediaRules.SelectBestPrefixMatch(
                store.Servers, s => s.Id, s => s.BaseUrl, store.ActiveServerId, url);
            if (server == null) return false;
            matched = true;
            if (!string.IsNullOrEmpty(server.Secret))
            {
                headerName = "X-Emby-Token";
                headerValue = server.Secret;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Streaming DownloadHandler that enforces a strict byte cap while receiving chunks
        /// so oversized server responses are aborted mid-transfer before exhausting headset RAM.
        /// </summary>
        sealed class BoundedDownloadHandler : DownloadHandlerScript
        {
            const int ChunkBufferSize = 16 * 1024;
            readonly int maxBytes;
            readonly MemoryStream buffer;
            bool disposed;

            public bool ExceededLimit { get; private set; }

            public BoundedDownloadHandler(int maxBytes) : base(new byte[ChunkBufferSize])
            {
                this.maxBytes = Math.Max(1, maxBytes);
                buffer = new MemoryStream(Math.Min(this.maxBytes, 64 * 1024));
            }

            protected override void ReceiveContentLengthHeader(ulong contentLength)
            {
                if (contentLength > (ulong)maxBytes)
                    ExceededLimit = true;
            }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (disposed || ExceededLimit) return false;
                if (data == null || dataLength <= 0) return true;
                if (buffer.Length + dataLength > maxBytes)
                {
                    ExceededLimit = true;
                    buffer.SetLength(0);
                    return false;
                }
                buffer.Write(data, 0, dataLength);
                return true;
            }

            public byte[] ToArray() => disposed || ExceededLimit ? Array.Empty<byte>() : buffer.ToArray();

            public string GetUtf8Text()
            {
                if (disposed || ExceededLimit || buffer.Length == 0) return "";
                byte[] bytes = buffer.ToArray();
                return Encoding.UTF8.GetString(bytes);
            }

            public void ReleaseBuffer()
            {
                if (disposed) return;
                disposed = true;
                buffer.Dispose();
            }
        }

        internal int AuthVersion => store != null ? store.AuthVersion : 0;

        internal string GetServerCacheScope(EmbyServerEntry server)
        {
            if (server == null) return "";
            string raw = (server.BaseUrl ?? "") + "|" + (server.UserId ?? "") + "|" + (server.Secret ?? "");
            string hash;
            using (var sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                    sb.Append(digest[i].ToString("x2", CultureInfo.InvariantCulture));
                hash = sb.ToString();
            }
            return $"{server.Id}|v{AuthVersion}|{hash}";
        }

        internal bool TryResolveServerAndItem(string mediaKey, out EmbyServerEntry server, out string itemId)
        {
            server = null;
            itemId = "";
            if (!EmbyChapterRules.TryParseEmbyMediaKey(mediaKey, out string serverId, out itemId))
                return false;
            server = store.FindById(serverId);
            return server != null && !string.IsNullOrEmpty(server.Secret) && !string.IsNullOrEmpty(itemId);
        }

        internal IEnumerator FetchItemChaptersAndTrickplayJson(
            EmbyServerEntry server,
            string itemId,
            Action<string, long, string> done)
        {
            const int MaxMetadataJsonBytes = 2 * 1024 * 1024;
            if (server == null || string.IsNullOrEmpty(server.Secret) || string.IsNullOrEmpty(server.UserId) || string.IsNullOrEmpty(itemId))
            {
                done?.Invoke("", 0, "无效的 Emby 服务器或条目");
                yield break;
            }
            string uid = Uri.EscapeDataString(server.UserId);
            string url = EmbyRules.BuildEndpointUrl(
                server.BaseUrl,
                $"/Users/{uid}/Items/{Uri.EscapeDataString(itemId)}?Fields=Chapters,Trickplay,MediaSources");
            if (string.IsNullOrEmpty(url))
            {
                done?.Invoke("", 0, "地址无效");
                yield break;
            }
            var handler = new BoundedDownloadHandler(MaxMetadataJsonBytes);
            using var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET);
            req.downloadHandler = handler;
            req.timeout = HttpTimeoutSeconds;
            req.redirectLimit = 0;
            req.SetRequestHeader("Accept", "application/json");
            req.SetRequestHeader("Authorization", AuthHeader(server.Secret));
            req.SetRequestHeader("X-Emby-Token", server.Secret);
            try
            {
                yield return req.SendWebRequest();
                long code = req.responseCode;
                if (handler.ExceededLimit)
                {
                    done?.Invoke("", code, "响应超过大小上限");
                    yield break;
                }
                if (req.result == UnityWebRequest.Result.ConnectionError || req.result == UnityWebRequest.Result.DataProcessingError)
                {
                    done?.Invoke("", code, "无法连接到 Emby 服务器");
                    yield break;
                }
                if (code >= 300 && code < 400)
                {
                    done?.Invoke("", code, "服务器返回重定向");
                    yield break;
                }
                if (code < 200 || code >= 300)
                {
                    done?.Invoke("", code, $"HTTP {code}");
                    yield break;
                }
                done?.Invoke(handler.GetUtf8Text(), code, "");
            }
            finally
            {
                handler.ReleaseBuffer();
            }
        }

        internal IEnumerator FetchAuthorizedBytes(
            EmbyServerEntry server,
            string url,
            int timeoutSec,
            int maxBytes,
            Action<byte[], long, string> done)
        {
            if (server == null || string.IsNullOrEmpty(server.Secret) || string.IsNullOrEmpty(url))
            {
                done?.Invoke(null, 0, "地址或凭据无效");
                yield break;
            }
            int effectiveMax = maxBytes > 0 ? maxBytes : 12 * 1024 * 1024;
            var handler = new BoundedDownloadHandler(effectiveMax);
            using var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET);
            req.downloadHandler = handler;
            req.timeout = Math.Max(2, timeoutSec);
            req.redirectLimit = 0;
            req.SetRequestHeader("Authorization", AuthHeader(server.Secret));
            req.SetRequestHeader("X-Emby-Token", server.Secret);
            try
            {
                yield return req.SendWebRequest();
                long code = req.responseCode;
                if (handler.ExceededLimit)
                {
                    done?.Invoke(null, code, "响应超过大小上限");
                    yield break;
                }
                if (req.result != UnityWebRequest.Result.Success || code < 200 || code >= 300)
                {
                    done?.Invoke(null, code, code > 0 ? $"HTTP {code}" : "网络请求失败");
                    yield break;
                }
                byte[] data = handler.ToArray();
                if (data == null || data.Length == 0)
                {
                    done?.Invoke(null, code, "响应为空");
                    yield break;
                }
                done?.Invoke(data, code, "");
            }
            finally
            {
                handler.ReleaseBuffer();
            }
        }

        internal IEnumerator FetchAuthorizedTexture(
            EmbyServerEntry server,
            string url,
            int timeoutSec,
            Action<Texture2D, long, string> done,
            int maxDownloadBytes = 4 * 1024 * 1024,
            int maxDimension = EmbyChapterRules.MaxDecodedTextureDimension,
            long maxPixels = EmbyChapterRules.MaxDecodedTexturePixels,
            long maxEstimatedBytes = 24L * 1024L * 1024L)
        {
            if (server == null || string.IsNullOrEmpty(server.Secret) || string.IsNullOrEmpty(url))
            {
                done?.Invoke(null, 0, "地址或凭据无效");
                yield break;
            }
            int capBytes = Math.Max(64 * 1024, maxDownloadBytes);
            int capDim = Math.Max(64, maxDimension);
            long capPixels = Math.Max(65_536L, maxPixels);
            long capEstBytes = Math.Max(256 * 1024L, maxEstimatedBytes);

            byte[] data = null;
            long code = 0;
            string err = "";
            yield return FetchAuthorizedBytes(server, url, timeoutSec, capBytes, (bytes, c, e) =>
            {
                data = bytes;
                code = c;
                err = e;
            });

            if (!string.IsNullOrEmpty(err) || data == null || data.Length == 0)
            {
                done?.Invoke(null, code, string.IsNullOrEmpty(err) ? "纹理加载失败" : err);
                yield break;
            }

            // Pre-decode header dimension guard: reject decompression bombs BEFORE Texture2D allocation or LoadImage.
            if (!EmbyChapterRules.ValidateImageBytesForDecode(
                data, 0, data.Length, capDim, capPixels, capEstBytes, out _, out _))
            {
                done?.Invoke(null, code, "图片尺寸超过上限或格式不受支持");
                yield break;
            }

            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: false);
            bool loaded = false;
            try
            {
                loaded = ImageConversion.LoadImage(tex, data, markNonReadable: true);
            }
            catch (Exception)
            {
                loaded = false;
            }
            if (!loaded)
            {
                UnityEngine.Object.Destroy(tex);
                done?.Invoke(null, code, "纹理解码失败");
                yield break;
            }

            // Second-line post-decode dimension and pixel guard.
            long actualPixels = (long)tex.width * tex.height;
            if (tex.width <= 0 || tex.height <= 0 ||
                tex.width > capDim || tex.height > capDim ||
                actualPixels > capPixels || actualPixels * 4L > capEstBytes)
            {
                UnityEngine.Object.Destroy(tex);
                done?.Invoke(null, code, "图片分辨率超过上限");
                yield break;
            }
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            done?.Invoke(tex, code, "");
        }

        string AuthHeader(string token = "") =>
            EmbyRules.BuildAuthorizationHeader("ABPlayer", SystemInfo.deviceModel, store.DeviceId, Application.version, token);

        public IEnumerator AuthenticateAndProbe(
            EmbyServerEntry server,
            string rawSecret,
            int timeoutSec,
            Action<EmbyAuthResult> done)
        {
            var result = new EmbyAuthResult();
            if (!EmbyStore.ValidateAndNormalize(server, rawSecret, out var clean, out var err))
            {
                result.Error = err;
                done?.Invoke(result);
                yield break;
            }
            // 1. Public server info
            JObject pub = null;
            string pubErr = "";
            long pubCode = 0;
            yield return SendJson(EmbyRules.BuildEndpointUrl(clean.BaseUrl, "/System/Info/Public"), "GET", null, "", timeoutSec, (j, c, e) => { pub = j; pubCode = c; pubErr = e; });
            if (!string.IsNullOrEmpty(pubErr))
            {
                result.Error = pubErr;
                done?.Invoke(result);
                yield break;
            }
            if (pub != null)
            {
                string product = ((string)pub["ProductName"] ?? "").ToLowerInvariant();
                result.DetectedKind = product.Contains("jellyfin") ? RemoteMediaRules.KindJellyfin : RemoteMediaRules.KindEmby;
                result.ServerName = ((string)pub["ServerName"] ?? "").Trim();
            }

            // 2. Password -> exchange for AccessToken
            if (clean.AuthMode == RemoteMediaRules.AuthPassword)
            {
                var body = new JObject
                {
                    ["Username"] = clean.Username ?? "",
                    ["Pw"] = rawSecret ?? ""
                };
                JObject auth = null;
                long code = 0;
                string aErr = "";
                yield return SendJson(EmbyRules.BuildEndpointUrl(clean.BaseUrl, "/Users/AuthenticateByName"), "POST", body, "", timeoutSec, (j, c, e) => { auth = j; code = c; aErr = e; });
                if (!string.IsNullOrEmpty(aErr) || code == 401 || code == 403)
                {
                    result.Error = (code == 401 || code == 403) ? "用户名或密码错误" : aErr;
                    done?.Invoke(result);
                    yield break;
                }
                string tok = (string)auth?["AccessToken"] ?? "";
                string uid = (string)auth?["User"]?["Id"] ?? "";
                if (string.IsNullOrEmpty(tok) || string.IsNullOrEmpty(uid))
                {
                    result.Error = "登录成功但未返回有效令牌或用户 ID";
                    done?.Invoke(result);
                    yield break;
                }
                result.Ok = true;
                result.AccessToken = tok;
                result.UserId = uid;
                done?.Invoke(result);
                yield break;
            }

            // 3. API Key or Token verification
            string secret = rawSecret ?? "";
            if (string.IsNullOrEmpty(secret))
            {
                result.Error = "缺少 API Key 或访问令牌";
                done?.Invoke(result);
                yield break;
            }
            string userId = clean.UserId;
            if (!string.IsNullOrEmpty(userId))
            {
                long code = 0;
                string uErr = "";
                yield return SendJson(EmbyRules.BuildEndpointUrl(clean.BaseUrl, "/Users/" + Uri.EscapeDataString(userId)), "GET", null, secret, timeoutSec, (j, c, e) => { code = c; uErr = e; });
                if (!string.IsNullOrEmpty(uErr) || code == 401 || code == 403 || code >= 400)
                {
                    result.Error = (code == 401 || code == 403) ? "API Key / 令牌无效" : (string.IsNullOrEmpty(uErr) ? $"验证失败 (HTTP {code})" : uErr);
                    done?.Invoke(result);
                    yield break;
                }
                result.Ok = true;
                result.AccessToken = secret;
                result.UserId = userId;
                done?.Invoke(result);
                yield break;
            }

            // Discover userId when omitted (typical for API Key mode).
            JToken usersTok = null;
            long uc = 0;
            string ue = "";
            yield return SendJsonToken(EmbyRules.BuildEndpointUrl(clean.BaseUrl, "/Users"), "GET", null, secret, timeoutSec, (t, c, e) => { usersTok = t; uc = c; ue = e; });
            if (!string.IsNullOrEmpty(ue) || uc == 401 || uc == 403)
            {
                result.Error = (uc == 401 || uc == 403) ? "API Key 无效或无权读取用户列表" : ue;
                done?.Invoke(result);
                yield break;
            }
            if (usersTok is JArray arr && arr.Count > 0)
            {
                string pickedId = "";
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject u) continue;
                    string uname = (string)u["Name"] ?? "";
                    string uid = (string)u["Id"] ?? "";
                    if (string.IsNullOrEmpty(uid)) continue;
                    if (!string.IsNullOrEmpty(clean.Username) && string.Equals(uname, clean.Username, StringComparison.OrdinalIgnoreCase))
                    {
                        pickedId = uid;
                        break;
                    }
                    if (string.IsNullOrEmpty(pickedId)) pickedId = uid;
                }
                userId = pickedId;
            }
            if (string.IsNullOrEmpty(userId))
            {
                result.Error = "未找到可用用户，请在配置中手动填写 UserId 或用户名";
                done?.Invoke(result);
                yield break;
            }
            result.Ok = true;
            result.AccessToken = secret;
            result.UserId = userId;
            done?.Invoke(result);
        }

        public IEnumerator FetchViews(EmbyServerEntry server, Action<List<EmbyLibraryView>, string> done)
        {
            if (server == null || string.IsNullOrEmpty(server.Secret) || string.IsNullOrEmpty(server.UserId))
            {
                done?.Invoke(new List<EmbyLibraryView>(), "Emby 尚未登录或缺少 UserId");
                yield break;
            }
            string url = EmbyRules.BuildEndpointUrl(server.BaseUrl, $"/Users/{Uri.EscapeDataString(server.UserId)}/Views");
            JObject resp = null;
            string err = "";
            long code = 0;
            yield return SendJson(url, "GET", null, server.Secret, HttpTimeoutSeconds, (j, c, e) => { resp = j; code = c; err = e; });
            if (!string.IsNullOrEmpty(err) || code == 401 || code == 403)
            {
                done?.Invoke(new List<EmbyLibraryView>(), (code == 401 || code == 403) ? "Emby 凭据已失效，请重新登录" : err);
                yield break;
            }
            var views = new List<EmbyLibraryView>
            {
                new EmbyLibraryView { Id = "__resume", Name = "继续观看", CollectionType = "resume" },
                new EmbyLibraryView { Id = "__latest", Name = "最近添加", CollectionType = "movies" }
            };
            if (resp?["Items"] is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject row) continue;
                    string ctype = ((string)row["CollectionType"] ?? "").ToLowerInvariant();
                    if (ctype == "music" || ctype == "books" || ctype == "playlists" || ctype == "photos") continue;
                    string id = (string)row["Id"] ?? "";
                    string name = (string)row["Name"] ?? "";
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;
                    views.Add(new EmbyLibraryView { Id = id, Name = name, CollectionType = ctype });
                }
            }
            done?.Invoke(views, "");
        }

        public IEnumerator BrowseView(EmbyServerEntry server, string viewId, string search, string cursor, bool portrait, Action<CatalogPage> done)
        {
            var page = new CatalogPage();
            if (server == null || string.IsNullOrEmpty(server.Secret) || string.IsNullOrEmpty(server.UserId))
            {
                page.Message = "请先在「管理服务器」中添加或登录 Emby";
                done?.Invoke(page);
                yield break;
            }
            int startIndex = 0;
            int.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out startIndex);
            string uid = Uri.EscapeDataString(server.UserId);
            string rel;
            bool isArrayResponse = false;
            if (!string.IsNullOrWhiteSpace(search))
            {
                rel = $"/Users/{uid}/Items?Recursive=true&IncludeItemTypes=Movie,Series,Video&SearchTerm={Uri.EscapeDataString(search.Trim())}&Fields=PrimaryImageAspectRatio,UserData,ProductionYear,Overview&ImageTypeLimit=1&StartIndex={startIndex}&Limit={PageSize}";
            }
            else if (viewId == "__resume")
            {
                rel = $"/Users/{uid}/Items/Resume?MediaTypes=Video&Fields=PrimaryImageAspectRatio,UserData,ProductionYear,Overview&ImageTypeLimit=1&StartIndex={startIndex}&Limit={PageSize}";
            }
            else if (viewId == "__latest")
            {
                rel = $"/Users/{uid}/Items/Latest?IncludeItemTypes=Movie,Series,Video&Fields=PrimaryImageAspectRatio,UserData,ProductionYear&ImageTypeLimit=1&Limit={PageSize}";
                isArrayResponse = true;
            }
            else
            {
                rel = $"/Users/{uid}/Items?ParentId={Uri.EscapeDataString(viewId)}&Recursive=true&IncludeItemTypes=Movie,Series,Video&SortBy=DateCreated,SortName&SortOrder=Descending&Fields=PrimaryImageAspectRatio,UserData,ProductionYear&ImageTypeLimit=1&StartIndex={startIndex}&Limit={PageSize}";
            }

            JToken tok = null;
            long code = 0;
            string err = "";
            yield return SendJsonToken(EmbyRules.BuildEndpointUrl(server.BaseUrl, rel), "GET", null, server.Secret, HttpTimeoutSeconds, (t, c, e) => { tok = t; code = c; err = e; });
            if (!string.IsNullOrEmpty(err) || code == 401 || code == 403)
            {
                page.Message = (code == 401 || code == 403) ? "Emby 鉴权失败，请重新登录" : err;
                done?.Invoke(page);
                yield break;
            }
            JArray items = isArrayResponse ? tok as JArray : (tok as JObject)?["Items"] as JArray;
            int total = isArrayResponse ? (items?.Count ?? 0) : ((int?)(tok as JObject)?["TotalRecordCount"] ?? (items?.Count ?? 0));
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] is not JObject row) continue;
                    var media = ParseCatalogMedia(server, row, portrait && viewId != "__resume");
                    if (media != null) page.Items.Add(media);
                }
            }
            if (!isArrayResponse && startIndex + (items?.Count ?? 0) < total && (items?.Count ?? 0) > 0)
                page.Next = (startIndex + items.Count).ToString(CultureInfo.InvariantCulture);
            done?.Invoke(page);
        }

        CatalogMedia ParseCatalogMedia(EmbyServerEntry server, JObject row, bool preferPortrait)
        {
            string id = (string)row["Id"] ?? "";
            string name = ((string)row["Name"] ?? "").Trim();
            string type = (string)row["Type"] ?? "";
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) return null;
            var tags = row["ImageTags"] as JObject;
            string primaryTag = (string)tags?["Primary"] ?? "";
            string thumbTag = (string)tags?["Thumb"] ?? "";
            string cover;
            if (!preferPortrait && !string.IsNullOrEmpty(thumbTag))
                cover = EmbyRules.BuildThumbOrPrimaryImageUrl(server.BaseUrl, id, thumbTag, primaryTag, 640);
            else if (!string.IsNullOrEmpty(primaryTag))
                cover = EmbyRules.BuildPrimaryImageUrl(server.BaseUrl, id, primaryTag, preferPortrait ? 420 : 640);
            else
            {
                string seriesId = (string)row["SeriesId"] ?? "";
                string seriesTag = (string)row["SeriesPrimaryImageTag"] ?? "";
                cover = !string.IsNullOrEmpty(seriesId) ? EmbyRules.BuildPrimaryImageUrl(server.BaseUrl, seriesId, seriesTag, 420) : "";
            }

            string author = (string)row["SeriesName"] ?? "";
            if (type == "Episode")
                author = EmbyRules.FormatEpisodeSubhead(author, (int?)row["ParentIndexNumber"] ?? 0, (int?)row["IndexNumber"] ?? 0, (int?)row["IndexNumberEnd"] ?? 0);
            else if (string.IsNullOrEmpty(author) && row["ProductionYear"] != null)
                author = row["ProductionYear"].ToString();

            string uri = RemoteMediaRules.BuildEmbyItemUri(server.Id, id);
            string rowSeriesId = (string)row["SeriesId"] ?? "";
            string rowSeasonId = (string)row["SeasonId"] ?? "";
            string rowSeriesName = (string)row["SeriesName"] ?? "";
            itemIndex[uri] = (server.Id, id, type, rowSeriesId, rowSeasonId, rowSeriesName);
            long runTicks = (long?)row["RunTimeTicks"] ?? 0L;
            long posTicks = (long?)row["UserData"]?["PlaybackPositionTicks"] ?? 0L;
            return new CatalogMedia
            {
                Source = RemoteMediaRules.EmbySourceId,
                Uri = uri,
                Value = id,
                Title = name,
                Author = author,
                Cover = cover,
                Duration = (float)EmbyRules.TicksToSeconds(runTicks),
                ResumeSeconds = EmbyRules.TicksToSeconds(posTicks),
                Projection = "flat",
                Layout = "mono"
            };
        }

        public IEnumerator FetchItemDetail(EmbyServerEntry server, string itemId, Action<EmbyItemDetail, string> done)
        {
            if (server == null || string.IsNullOrEmpty(itemId)) { done?.Invoke(null, "无效条目"); yield break; }
            string uid = Uri.EscapeDataString(server.UserId);
            string url = EmbyRules.BuildEndpointUrl(server.BaseUrl, $"/Users/{uid}/Items/{Uri.EscapeDataString(itemId)}?Fields=Overview,MediaSources,ProductionYear,CommunityRating,UserData");
            JObject row = null;
            string err = "";
            long code = 0;
            yield return SendJson(url, "GET", null, server.Secret, HttpTimeoutSeconds, (j, c, e) => { row = j; code = c; err = e; });
            if (!string.IsNullOrEmpty(err) || row == null) { done?.Invoke(null, string.IsNullOrEmpty(err) ? $"加载详情失败 (HTTP {code})" : err); yield break; }

            var detail = new EmbyItemDetail
            {
                ServerId = server.Id,
                Id = (string)row["Id"] ?? itemId,
                Name = (string)row["Name"] ?? "",
                Type = (string)row["Type"] ?? "",
                SeriesId = (string)row["SeriesId"] ?? "",
                SeasonId = (string)row["SeasonId"] ?? "",
                SeriesName = (string)row["SeriesName"] ?? "",
                Overview = (string)row["Overview"] ?? "",
                Year = (int?)row["ProductionYear"] ?? 0,
                Rating = (float?)row["CommunityRating"] ?? 0f,
                DurationSeconds = EmbyRules.TicksToSeconds((long?)row["RunTimeTicks"] ?? 0L),
                ResumeSeconds = EmbyRules.TicksToSeconds((long?)row["UserData"]?["PlaybackPositionTicks"] ?? 0L),
                Video3DFormat = (string)row["Video3DFormat"] ?? "",
                CoverUrl = EmbyRules.BuildPrimaryImageUrl(server.BaseUrl, itemId, (string)row["ImageTags"]?["Primary"] ?? "", 480)
            };
            if (row["MediaSources"] is JArray srcs)
            {
                for (int i = 0; i < srcs.Count; i++)
                    if (srcs[i] is JObject so) detail.Sources.Add(ParseMediaSource(server, itemId, so));
            }
            if (detail.Type == "Series")
            {
                string sUrl = EmbyRules.BuildEndpointUrl(server.BaseUrl, $"/Shows/{Uri.EscapeDataString(itemId)}/Seasons?UserId={uid}");
                JObject sResp = null;
                yield return SendJson(sUrl, "GET", null, server.Secret, HttpTimeoutSeconds, (j, c, e) => sResp = j);
                if (sResp?["Items"] is JArray sArr)
                {
                    for (int i = 0; i < sArr.Count; i++)
                    {
                        if (sArr[i] is not JObject sr) continue;
                        string sid = (string)sr["Id"] ?? "";
                        if (string.IsNullOrEmpty(sid)) continue;
                        detail.Seasons.Add(new EmbySeasonInfo
                        {
                            Id = sid,
                            Name = (string)sr["Name"] ?? $"第 {i + 1} 季",
                            IndexNumber = (int?)sr["IndexNumber"] ?? (i + 1)
                        });
                    }
                }
            }
            done?.Invoke(detail, "");
        }

        public IEnumerator FetchEpisodes(EmbyServerEntry server, string seriesId, string seasonId, Action<List<EmbyEpisodeInfo>, string> done)
        {
            var list = new List<EmbyEpisodeInfo>();
            string uid = Uri.EscapeDataString(server.UserId);
            const int epPageSize = 200;
            const int maxEpisodes = 2000;
            string seasonParam = string.IsNullOrEmpty(seasonId) ? "" : $"SeasonId={Uri.EscapeDataString(seasonId)}&";
            int startIndex = 0;
            int total = int.MaxValue;
            while (list.Count < maxEpisodes && startIndex < total)
            {
                string url = EmbyRules.BuildEndpointUrl(server.BaseUrl,
                    $"/Shows/{Uri.EscapeDataString(seriesId)}/Episodes?{seasonParam}UserId={uid}&Fields=UserData&StartIndex={startIndex}&Limit={epPageSize}");
                JObject resp = null;
                string err = "";
                yield return SendJson(url, "GET", null, server.Secret, HttpTimeoutSeconds, (j, c, e) => { resp = j; err = e; });
                if (!string.IsNullOrEmpty(err))
                {
                    if (list.Count == 0) { done?.Invoke(list, err); yield break; }
                    break;
                }
                var arr = resp?["Items"] as JArray;
                if (arr == null || arr.Count == 0) break;
                int reportedTotal = (int?)resp?["TotalRecordCount"] ?? 0;
                if (reportedTotal > 0) total = reportedTotal;
                for (int i = 0; i < arr.Count && list.Count < maxEpisodes; i++)
                {
                    if (arr[i] is not JObject er) continue;
                    string eid = (string)er["Id"] ?? "";
                    if (string.IsNullOrEmpty(eid)) continue;
                    list.Add(new EmbyEpisodeInfo
                    {
                        Id = eid,
                        Name = (string)er["Name"] ?? "",
                        IndexNumber = (int?)er["IndexNumber"] ?? 0,
                        IndexNumberEnd = (int?)er["IndexNumberEnd"] ?? 0,
                        SeasonNumber = (int?)er["ParentIndexNumber"] ?? 0,
                        DurationSeconds = EmbyRules.TicksToSeconds((long?)er["RunTimeTicks"] ?? 0L),
                        ResumeSeconds = EmbyRules.TicksToSeconds((long?)er["UserData"]?["PlaybackPositionTicks"] ?? 0L),
                        CoverUrl = EmbyRules.BuildPrimaryImageUrl(server.BaseUrl, eid, (string)er["ImageTags"]?["Primary"] ?? "", 420)
                    });
                }
                startIndex += arr.Count;
                if (arr.Count < epPageSize) break;
            }
            done?.Invoke(list, "");
        }

        public IEnumerator ResolvePlayback(CatalogMedia media, bool forceRefresh, Action<PlaybackSourceDescriptor> done) =>
            ResolvePlayback(media, 0, forceRefresh, done);

        public IEnumerator ResolvePlayback(CatalogMedia media, int partPage, bool forceRefresh, Action<PlaybackSourceDescriptor> done)
        {
            if (media == null || !RemoteMediaRules.TryParseEmbyItemUri(media.Uri, out string serverId, out string itemId))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "无效的 Emby 媒体标识", AllowPcRtx3D = false });
                yield break;
            }
            var server = store.FindById(serverId);
            if (server == null || string.IsNullOrEmpty(server.Secret))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "找不到对应的 Emby 服务器或未登录", AllowPcRtx3D = false });
                yield break;
            }

            EmbyEpisodeContext epCtx = null;
            int activeEpIdx = -1;
            EmbyEpisodeInfo targetEp = null;
            if (!episodeContexts.TryGetValue(media.Uri, out var foundCtx) &&
                TryGetEpisodeSeriesInfo(media.Uri, out string lazySeriesId, out string lazySeasonId, out string lazySeriesName))
            {
                List<EmbyEpisodeInfo> lazyEps = null;
                yield return FetchEpisodes(server, lazySeriesId, lazySeasonId, (list, _) => lazyEps = list);
                if (lazyEps != null && lazyEps.Count > 1)
                {
                    if (media.ResumeSeconds > 0.5)
                    {
                        for (int i = 0; i < lazyEps.Count; i++)
                            if (string.Equals(lazyEps[i].Id, itemId, StringComparison.Ordinal) && lazyEps[i].ResumeSeconds <= 0.5)
                                lazyEps[i].ResumeSeconds = media.ResumeSeconds;
                    }
                    RegisterEpisodeContext(server.Id, lazySeriesName, lazyEps);
                    episodeContexts.TryGetValue(media.Uri, out foundCtx);
                }
            }
            if (foundCtx != null && foundCtx.Episodes.Count > 0)
            {
                epCtx = foundCtx;
                if (partPage > 0 && partPage <= epCtx.Episodes.Count)
                {
                    activeEpIdx = partPage - 1;
                    targetEp = epCtx.Episodes[activeEpIdx];
                }
                else
                {
                    for (int i = 0; i < epCtx.Episodes.Count; i++)
                    {
                        if (string.Equals(epCtx.Episodes[i].Id, itemId, StringComparison.Ordinal))
                        {
                            activeEpIdx = i;
                            targetEp = epCtx.Episodes[i];
                            break;
                        }
                    }
                }
            }
            if (targetEp != null && !string.IsNullOrEmpty(targetEp.Id))
                itemId = targetEp.Id;
            string resolvedUri = RemoteMediaRules.BuildEmbyItemUri(server.Id, itemId);

            string preferredSourceId = "";
            bool forceTranscode = false;
            if (pendingPlayOptions.TryGetValue(resolvedUri, out var opt) ||
                pendingPlayOptions.TryGetValue(media.Uri, out opt))
            {
                preferredSourceId = opt.MediaSourceId;
                forceTranscode = opt.ForceTranscode;
            }

            var body = new JObject
            {
                ["UserId"] = server.UserId,
                ["DeviceProfile"] = BuildDeviceProfile(forceTranscode),
                ["AutoOpenLiveStream"] = true
            };
            if (!string.IsNullOrEmpty(preferredSourceId))
                body["MediaSourceId"] = preferredSourceId;
            if (forceTranscode)
            {
                body["EnableDirectPlay"] = false;
                body["EnableDirectStream"] = false;
                body["EnableTranscoding"] = true;
            }

            string url = EmbyRules.BuildEndpointUrl(server.BaseUrl, $"/Items/{Uri.EscapeDataString(itemId)}/PlaybackInfo?UserId={Uri.EscapeDataString(server.UserId)}");
            JObject resp = null;
            string err = "";
            long code = 0;
            yield return SendJson(url, "POST", body, server.Secret, HttpTimeoutSeconds, (j, c, e) => { resp = j; code = c; err = e; });
            if (!string.IsNullOrEmpty(err) || resp == null)
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = (code == 401 || code == 403) ? "Emby 鉴权失败，请重新登录" : (string.IsNullOrEmpty(err) ? $"获取播放信息失败 (HTTP {code})" : err), AllowPcRtx3D = false });
                yield break;
            }

            string playSessionId = (string)resp["PlaySessionId"] ?? "";
            var sources = resp["MediaSources"] as JArray;
            JObject chosen = null;
            if (sources != null && sources.Count > 0)
            {
                if (!string.IsNullOrEmpty(preferredSourceId))
                {
                    for (int i = 0; i < sources.Count; i++)
                        if (sources[i] is JObject so && (string)so["Id"] == preferredSourceId) { chosen = so; break; }
                }
                chosen ??= sources[0] as JObject;
            }
            if (chosen == null)
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "Emby 未返回可用媒体源", AllowPcRtx3D = false });
                yield break;
            }

            var parsed = ParseMediaSource(server, itemId, chosen);
            string playUrl = "";
            string playMethod = "DirectPlay";
            string mimeType = "";
            if (!forceTranscode && parsed.SupportsDirectPlay)
            {
                string container = string.IsNullOrEmpty(parsed.Container) ? "mp4" : parsed.Container.Split(',')[0];
                playUrl = !string.IsNullOrEmpty(parsed.DirectStreamUrl)
                    ? EmbyRules.ResolveEmbyPlayUrl(server.BaseUrl, parsed.DirectStreamUrl)
                    : EmbyRules.BuildEndpointUrl(server.BaseUrl, $"/Videos/{Uri.EscapeDataString(itemId)}/stream.{Uri.EscapeDataString(container)}?Static=true&MediaSourceId={Uri.EscapeDataString(parsed.Id)}");
                playMethod = "DirectPlay";
            }
            else if (!forceTranscode && parsed.SupportsDirectStream && !string.IsNullOrEmpty(parsed.DirectStreamUrl))
            {
                playUrl = EmbyRules.ResolveEmbyPlayUrl(server.BaseUrl, parsed.DirectStreamUrl);
                playMethod = "DirectStream";
            }
            else if (parsed.SupportsTranscoding && !string.IsNullOrEmpty(parsed.TranscodingUrl))
            {
                playUrl = EmbyRules.ResolveEmbyPlayUrl(server.BaseUrl, parsed.TranscodingUrl);
                playMethod = "Transcode";
                if (playUrl.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0)
                    mimeType = "application/x-mpegURL";
            }
            else
            {
                string container = string.IsNullOrEmpty(parsed.Container) ? "mp4" : parsed.Container.Split(',')[0];
                playUrl = EmbyRules.BuildEndpointUrl(server.BaseUrl, $"/Videos/{Uri.EscapeDataString(itemId)}/stream.{Uri.EscapeDataString(container)}?Static=true&MediaSourceId={Uri.EscapeDataString(parsed.Id)}");
            }

            // Never leak token via headers on cross-origin 302 redirects (e.g., emby2alist).
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Emby-Token"] = server.Secret,
                ["Authorization"] = AuthHeader(server.Secret),
                ["User-Agent"] = CloudDriveRules.Open115UserAgent
            };
            var desc = PlaybackSourceDescriptor.FromSingleUrl(
                CatalogMedia.CanonicalKeyOf(RemoteMediaRules.EmbySourceId, resolvedUri),
                RemoteMediaRules.EmbySourceId, playUrl,
                headers: headers, seekable: true, bypassCache: true, strictOriginHeaders: true, mimeType: mimeType);
            if (desc.VideoTrack != null) desc.VideoTrack.HeaderScopeOrigin = server.BaseUrl;
            desc.AllowPcRtx3D = false;
            desc.AuthVersion = store.AuthVersion;
            if (targetEp != null)
            {
                string epLabel = EmbyRules.FormatEpisodePartLabel(targetEp.SeasonNumber, targetEp.IndexNumber, targetEp.IndexNumberEnd, targetEp.Name, activeEpIdx + 1);
                desc.Title = string.IsNullOrEmpty(epCtx?.SeriesName) ? epLabel : $"{epCtx.SeriesName} · {epLabel}";
                desc.DurationSeconds = targetEp.DurationSeconds > 0 ? targetEp.DurationSeconds : EmbyRules.TicksToSeconds((long?)chosen["RunTimeTicks"] ?? 0L);
                desc.StartPositionMs = targetEp.ResumeSeconds > 0.5 ? (long)(targetEp.ResumeSeconds * 1000d) : 0L;
            }
            else
            {
                desc.Title = media.Title ?? "";
                desc.DurationSeconds = media.Duration > 0 ? media.Duration : EmbyRules.TicksToSeconds((long?)chosen["RunTimeTicks"] ?? 0L);
                desc.StartPositionMs = media.ResumeSeconds > 0.5 ? (long)(media.ResumeSeconds * 1000d) : 0L;
            }
            if (epCtx != null && epCtx.Episodes.Count > 1 && activeEpIdx >= 0)
            {
                desc.PartPage = activeEpIdx + 1;
                for (int i = 0; i < epCtx.Episodes.Count; i++)
                {
                    var ep = epCtx.Episodes[i];
                    desc.Parts.Add(new PlaybackPartInfo
                    {
                        Page = i + 1,
                        Label = EmbyRules.FormatEpisodePartLabel(ep.SeasonNumber, ep.IndexNumber, ep.IndexNumberEnd, ep.Name, i + 1),
                        DurationSeconds = ep.DurationSeconds,
                        Url = RemoteMediaRules.BuildEmbyItemUri(server.Id, ep.Id)
                    });
                }
            }
            desc.EmbyServerId = server.Id;
            desc.EmbyItemId = itemId;
            desc.EmbyPlaySessionId = playSessionId;
            desc.EmbyMediaSourceId = parsed.Id;
            desc.EmbyPlayMethod = playMethod;
            desc.ExternalSubtitles.AddRange(parsed.Subtitles);

            string v3d = (string)chosen["Video3DFormat"] ?? "";
            if (EmbyRules.MapVideo3DFormat(v3d, out string proj, out string layout))
            {
                desc.ViewType = proj;
                desc.StereoMode = layout;
            }
            else if (RemoteMediaRules.TryDetectVrAndStereoFromFilename(desc.Title, out proj, out layout))
            {
                desc.ViewType = proj;
                desc.StereoMode = layout;
            }
            done?.Invoke(desc);
        }

        public IEnumerator ReportSessionState(
            string endpoint, // "/Sessions/Playing" | "/Sessions/Playing/Progress" | "/Sessions/Playing/Stopped"
            PlaybackSourceDescriptor desc,
            long positionMs,
            bool isPaused,
            string eventName = "")
        {
            if (desc == null || string.IsNullOrEmpty(desc.EmbyServerId) || string.IsNullOrEmpty(desc.EmbyItemId))
                yield break;
            string epUri = RemoteMediaRules.BuildEmbyItemUri(desc.EmbyServerId, desc.EmbyItemId);
            if (episodeContexts.TryGetValue(epUri, out var ctx) && ctx != null)
            {
                double sec = RemoteMediaRules.SanitizeResumeSeconds(positionMs / 1000d, desc.DurationSeconds);
                for (int i = 0; i < ctx.Episodes.Count; i++)
                {
                    if (string.Equals(ctx.Episodes[i].Id, desc.EmbyItemId, StringComparison.Ordinal))
                    {
                        ctx.Episodes[i].ResumeSeconds = sec;
                        break;
                    }
                }
            }
            var server = store.FindById(desc.EmbyServerId);
            if (server == null || string.IsNullOrEmpty(server.Secret)) yield break;
            var body = new JObject
            {
                ["ItemId"] = desc.EmbyItemId,
                ["MediaSourceId"] = desc.EmbyMediaSourceId ?? "",
                ["PlaySessionId"] = desc.EmbyPlaySessionId ?? "",
                ["PlayMethod"] = string.IsNullOrEmpty(desc.EmbyPlayMethod) ? "DirectPlay" : desc.EmbyPlayMethod,
                ["PositionTicks"] = EmbyRules.MsToTicks(Math.Max(0L, positionMs)),
                ["IsPaused"] = isPaused,
                ["CanSeek"] = desc.Seekable
            };
            if (!string.IsNullOrEmpty(eventName)) body["EventName"] = eventName;
            yield return SendJson(EmbyRules.BuildEndpointUrl(server.BaseUrl, endpoint), "POST", body, server.Secret, 6, null);
        }

        EmbyMediaSourceInfo ParseMediaSource(EmbyServerEntry server, string itemId, JObject so)
        {
            var info = new EmbyMediaSourceInfo
            {
                Id = (string)so["Id"] ?? "",
                Name = (string)so["Name"] ?? (string)so["Container"] ?? "默认版本",
                Container = (string)so["Container"] ?? "",
                SupportsDirectPlay = (bool?)so["SupportsDirectPlay"] == true,
                SupportsDirectStream = (bool?)so["SupportsDirectStream"] == true,
                SupportsTranscoding = (bool?)so["SupportsTranscoding"] == true,
                DirectStreamUrl = (string)so["DirectStreamUrl"] ?? "",
                TranscodingUrl = (string)so["TranscodingUrl"] ?? "",
                ETag = (string)so["ETag"] ?? ""
            };
            if (so["MediaStreams"] is JArray streams)
            {
                for (int i = 0; i < streams.Count; i++)
                {
                    if (streams[i] is not JObject ms) continue;
                    if (!string.Equals((string)ms["Type"], "Subtitle", StringComparison.OrdinalIgnoreCase)) continue;
                    bool isExternal = (bool?)ms["IsExternal"] == true || !string.IsNullOrEmpty((string)ms["DeliveryUrl"]);
                    if (!isExternal) continue;
                    int idx = (int?)ms["Index"] ?? i;
                    string codec = (string)ms["Codec"] ?? "srt";
                    string delivery = (string)ms["DeliveryUrl"] ?? "";
                    string subUrl = !string.IsNullOrEmpty(delivery)
                        ? EmbyRules.ResolveEmbyPlayUrl(server.BaseUrl, delivery)
                        : EmbyRules.BuildEndpointUrl(server.BaseUrl, $"/Videos/{Uri.EscapeDataString(itemId)}/{Uri.EscapeDataString(info.Id)}/Subtitles/{idx}/Stream.{Uri.EscapeDataString(codec)}");
                    if (string.IsNullOrEmpty(subUrl)) continue;
                    var spec = new ExternalSubtitleSpec
                    {
                        Uri = subUrl,
                        Label = (string)ms["DisplayTitle"] ?? (string)ms["Language"] ?? $"字幕 {idx}",
                        Language = (string)ms["Language"] ?? "",
                        MimeType = EmbyRules.InferSubtitleMimeType(codec)
                    };
                    if (!string.IsNullOrEmpty(server.Secret))
                        spec.Headers["X-Emby-Token"] = server.Secret;
                    info.Subtitles.Add(spec);
                }
            }
            return info;
        }

        static bool DeviceSupportsAudio(string mime)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.DecodeCapabilities");
                return cls.CallStatic<bool>("supportsAudio", mime);
            }
            catch (Exception) { return false; }
#else
            return mime == "audio/mp4a-latm" || mime == "audio/opus" || mime == "audio/flac" || mime == "audio/mpeg";
#endif
        }

        static JObject BuildDeviceProfile(bool forceTranscode)
        {
            var audioCodecs = new List<string> { "aac", "mp3", "opus", "flac", "vorbis" };
            if (DeviceSupportsAudio("audio/ac3")) audioCodecs.Add("ac3");
            if (DeviceSupportsAudio("audio/eac3")) audioCodecs.Add("eac3");
            string audioCsv = string.Join(",", audioCodecs);

            var directPlay = new JArray();
            if (!forceTranscode)
            {
                directPlay.Add(new JObject
                {
                    ["Type"] = "Video",
                    ["Container"] = "mp4,m4v,mkv,webm,mov,ts",
                    ["VideoCodec"] = "h264,hevc,h265,vp9,av1",
                    ["AudioCodec"] = audioCsv
                });
            }
            return new JObject
            {
                ["Name"] = "ABPlayer",
                ["MaxStreamingBitrate"] = 120_000_000,
                ["DirectPlayProfiles"] = directPlay,
                ["TranscodingProfiles"] = new JArray
                {
                    new JObject
                    {
                        ["Type"] = "Video",
                        ["Container"] = "ts",
                        ["Protocol"] = "hls",
                        ["VideoCodec"] = "h264,hevc",
                        ["AudioCodec"] = "aac,mp3",
                        ["Context"] = "Streaming",
                        ["MaxAudioChannels"] = "6"
                    }
                },
                ["SubtitleProfiles"] = new JArray
                {
                    new JObject { ["Format"] = "srt", ["Method"] = "External" },
                    new JObject { ["Format"] = "vtt", ["Method"] = "External" },
                    new JObject { ["Format"] = "ass", ["Method"] = "External" },
                    new JObject { ["Format"] = "ssa", ["Method"] = "External" }
                }
            };
        }

        IEnumerator SendJson(string url, string method, JObject body, string token, int timeoutSec, Action<JObject, long, string> done)
        {
            yield return SendJsonToken(url, method, body, token, timeoutSec, (tok, code, err) =>
            {
                done?.Invoke(tok as JObject, code, err);
            });
        }

        IEnumerator SendJsonToken(string url, string method, JObject body, string token, int timeoutSec, Action<JToken, long, string> done)
        {
            if (string.IsNullOrEmpty(url)) { done?.Invoke(null, 0, "地址无效"); yield break; }
            using var req = new UnityWebRequest(url, method);
            if (body != null)
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body.ToString(Formatting.None)));
                req.SetRequestHeader("Content-Type", "application/json");
            }
            req.downloadHandler = new DownloadHandlerBuffer();
            req.timeout = Math.Max(2, timeoutSec);
            req.redirectLimit = 0;
            req.SetRequestHeader("Accept", "application/json");
            req.SetRequestHeader("Authorization", AuthHeader(token));
            if (!string.IsNullOrEmpty(token)) req.SetRequestHeader("X-Emby-Token", token);
            yield return req.SendWebRequest();
            long code = req.responseCode;
            if (req.result == UnityWebRequest.Result.ConnectionError || req.result == UnityWebRequest.Result.DataProcessingError)
            {
                done?.Invoke(null, code, "无法连接到 Emby 服务器，请检查地址与网络");
                yield break;
            }
            if (code >= 300 && code < 400)
            {
                done?.Invoke(null, code, "服务器返回重定向，请检查配置地址（如 HTTPS 或 /emby 子路径）");
                yield break;
            }
            if (code == 204 || string.IsNullOrWhiteSpace(req.downloadHandler.text))
            {
                done?.Invoke(null, code, "");
                yield break;
            }
            try { done?.Invoke(JToken.Parse(req.downloadHandler.text), code, ""); }
            catch (JsonException) { done?.Invoke(null, code, $"服务器返回 HTTP {code}"); }
        }
    }
}
