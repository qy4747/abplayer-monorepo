using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    public sealed partial class BilibiliClient
    {
        // ---------------------------------------------------------------------
        // Video View (Multi-P / PGC), DASH + durl PlayURL & On-Device Subtitles
        // ---------------------------------------------------------------------

        // Full Bilibili Web / PiliPlus DASH bitmask:
        // 16(DASH) | 64(HDR) | 128(4K) | 256(Dolby Audio) | 512(Dolby Vision) | 1024(8K) | 2048(AV1) = 4048.
        // Requesting 4048 matches Bilibili Web / PiliPlus so VIP high-res tracks are returned reliably;
        // DV/HDR filtering and SDR 4K (qn=120) preference happen client-side with PiliPlus-style tier supplementation.
        const string DashFnvalFull = "4048";

        public void InvalidateDashCache(string bvid, long cid = 0)
        {
            if (string.IsNullOrWhiteSpace(bvid) && cid <= 0)
            {
                dashCache.Clear();
                return;
            }
            string bvNeedle = string.IsNullOrWhiteSpace(bvid) ? "" : "|" + bvid.Trim() + "|";
            string cidSuffix = cid > 0 ? "|" + cid.ToString(CultureInfo.InvariantCulture) : "";
            var toRemove = new List<string>();
            foreach (string key in dashCache.Keys)
            {
                bool cidMatch = cid <= 0 || key.EndsWith(cidSuffix, StringComparison.Ordinal);
                bool bvMatch = string.IsNullOrEmpty(bvNeedle) ||
                               key.IndexOf(bvNeedle, StringComparison.OrdinalIgnoreCase) >= 0 ||
                               (cid > 0 && key.IndexOf("|pgc|", StringComparison.OrdinalIgnoreCase) >= 0);
                if (cidMatch && bvMatch)
                    toRemove.Add(key);
            }
            for (int i = 0; i < toRemove.Count; i++)
                dashCache.Remove(toRemove[i]);
        }

        public IEnumerator ResolveBilibiliParts(CatalogMedia media, Action<List<PlaybackPartInfo>, string> done)
        {
            if (media == null || string.IsNullOrWhiteSpace(media.Uri))
            {
                done?.Invoke(null, "缺少 B站视频地址");
                yield break;
            }

            yield return EnsureVisitorCookies();
            string resolvedUri = media.Uri.Trim();
            if (NeedsShortUrlResolution(resolvedUri))
                yield return ResolveShortUrl(ExtractUrlOrSelf(resolvedUri), u => resolvedUri = u);

            ViewInfo info = null;
            string error = null;
            if (TryExtractPgcId(resolvedUri, out long epId, out long seasonId))
            {
                yield return FetchPgcSeasonInfo(epId, seasonId, (v, e) => { info = v; error = e; });
            }
            else
            {
                yield return FetchViewInfo(resolvedUri, (v, e) => { info = v; error = e; });
                if (info != null && info.RedirectEpId > 0)
                {
                    yield return FetchPgcSeasonInfo(info.RedirectEpId, 0L, (v, e) => { info = v; error = e; });
                }
            }

            if (info == null)
            {
                done?.Invoke(null, string.IsNullOrEmpty(error) ? "获取 B站分 P 列表失败" : error);
                yield break;
            }

            var result = new List<PlaybackPartInfo>(info.Parts.Count);
            for (int i = 0; i < info.Parts.Count; i++)
            {
                var p = info.Parts[i];
                result.Add(new PlaybackPartInfo
                {
                    Page = p.Page,
                    Cid = p.Cid,
                    EpisodeId = p.EpisodeId,
                    PgcSection = p.PgcSection,
                    PgcPublishTime = p.PgcPublishTime,
                    AvmFileId = 0,
                    Label = p.Label,
                    DurationSeconds = p.DurationSeconds,
                    Url = p.Url
                });
            }
            done?.Invoke(result, null);
        }

        public IEnumerator ResolveOnlineSource(
            CatalogMedia media,
            int partPage,
            string preferredQuality,
            Action<PlaybackSourceDescriptor> done,
            bool forceRefresh = false)
        {
            if (media == null || string.IsNullOrWhiteSpace(media.Uri))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Source = "bilibili", Error = "缺少视频地址" });
                yield break;
            }

            yield return EnsureVisitorCookies();
            string resolvedUri = media.Uri.Trim();
            if (NeedsShortUrlResolution(resolvedUri))
                yield return ResolveShortUrl(ExtractUrlOrSelf(resolvedUri), u => resolvedUri = u);

            long roomId = LiveRoomId(resolvedUri);
            if (roomId > 0)
            {
                yield return ResolveLive(media, roomId, preferredQuality, done);
                yield break;
            }
            bool inputIsPgc = TryExtractPgcId(resolvedUri, out long requestedEpId, out long requestedSeasonId);
            int urlPage = ExtractExplicitPageNumber(resolvedUri);
            int requestedPage = partPage > 0 ? partPage : urlPage;

            ViewInfo info = null;
            string viewError = null;
            if (inputIsPgc)
            {
                // Switching by ep ID can reuse the current season without fetching
                // hundreds of episode records again. Never alias its active episode.
                if (requestedEpId > 0)
                {
                    string prefix = $"{AuthVersion}|pgc|";
                    foreach (var entry in viewCache)
                        if (entry.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                            Time.unscaledTime - entry.Value.fetchedAt < ViewCacheTtlSeconds &&
                            entry.Value.info.EpisodeMeta.ContainsKey(requestedEpId))
                        {
                            info = entry.Value.info;
                            break;
                        }
                }
                if (info == null)
                    yield return FetchPgcSeasonInfo(requestedEpId, requestedSeasonId, (v, e) => { info = v; viewError = e; });
            }
            else
            {
                yield return FetchViewInfo(resolvedUri, (v, e) => { info = v; viewError = e; });
                if (info != null && info.RedirectEpId > 0)
                {
                    requestedEpId = info.RedirectEpId;
                    yield return FetchPgcSeasonInfo(requestedEpId, 0L, (v, e) => { info = v; viewError = e; });
                }
            }

            if (info == null || (!info.IsPgc && string.IsNullOrEmpty(info.Bvid)))
            {
                done?.Invoke(new PlaybackSourceDescriptor
                {
                    Source = "bilibili",
                    Title = media.Title ?? "",
                    Error = string.IsNullOrEmpty(viewError) ? "B站视频信息获取失败" : viewError
                });
                yield break;
            }

            // Keep the full view description (or season synopsis) and statistics with this item.
            // The comment drawer and toolbar counter can then show them without another network request.
            media.BilibiliDescription = info.Description;
            media.MergeBilibiliStats(info.Stats);
            if (info.IsPgc)
            {
                yield return ResolvePgcSourceDescriptor(media, info, partPage, requestedEpId, preferredQuality, forceRefresh, done);
                yield break;
            }

            if (requestedPage <= 0 && partPage <= 0 && media.BilibiliCid > 0 && info.Parts.Count > 1)
            {
                int cidIdx = info.Parts.FindIndex(p => p.Cid == media.BilibiliCid);
                if (cidIdx >= 0)
                    requestedPage = info.Parts[cidIdx].Page > 0 ? info.Parts[cidIdx].Page : (cidIdx + 1);
            }
            if (requestedPage <= 0) requestedPage = 1;

            int clampedPage = info.Parts.Count > 0 ? Mathf.Clamp(requestedPage, 1, info.Parts.Count) : 1;
            PlaybackPartInfo activePart = info.Parts.Count >= clampedPage
                ? info.Parts[clampedPage - 1]
                : new PlaybackPartInfo
                {
                    Page = 1,
                    Cid = info.DefaultCid,
                    Label = "P1",
                    DurationSeconds = info.DurationSeconds,
                    Url = "https://www.bilibili.com/video/" + info.Bvid
                };

            long cid = activePart.Cid > 0 ? activePart.Cid : info.DefaultCid;
            if (cid <= 0)
            {
                done?.Invoke(new PlaybackSourceDescriptor
                {
                    Source = "bilibili",
                    Bvid = info.Bvid,
                    Aid = info.Aid,
                    Title = info.Title,
                    Error = "B站视频缺少有效 cid"
                });
                yield break;
            }

            double ugcDuration = activePart.DurationSeconds > 0 ? activePart.DurationSeconds : info.DurationSeconds;
            long ugcStartMs = 0L;
            if (media.ResumeSeconds > 0.5 && !(ugcDuration > 2d && media.ResumeSeconds >= ugcDuration - 2d))
            {
                bool matchesResumePart = media.BilibiliCid > 0
                    ? cid == media.BilibiliCid
                    : (urlPage > 0 ? clampedPage == urlPage : (partPage <= 0 || clampedPage == 1));
                if (matchesResumePart)
                    ugcStartMs = (long)Math.Round(media.ResumeSeconds * 1000d);
            }

            if (info.AuthorMid > 0 && media.AuthorMid <= 0)
                media.AuthorMid = info.AuthorMid;
            if (!string.IsNullOrEmpty(info.AvatarUrl) && string.IsNullOrEmpty(media.Avatar))
                media.Avatar = info.AvatarUrl;

            var descriptor = new PlaybackSourceDescriptor
            {
                ContentKey = $"bili:{info.Bvid}:p{clampedPage}:cid{cid}",
                Source = "bilibili",
                Bvid = info.Bvid,
                Aid = info.Aid,
                Cid = cid,
                PartPage = clampedPage,
                PartLabel = string.IsNullOrWhiteSpace(activePart.Label) ? $"P{clampedPage}" : activePart.Label,
                Title = !string.IsNullOrEmpty(info.Title) ? info.Title : (media.Title ?? info.Bvid),
                Author = !string.IsNullOrEmpty(info.Author) ? info.Author : (media.Author ?? ""),
                AuthorMid = info.AuthorMid > 0 ? info.AuthorMid : media.AuthorMid,
                AuthorAvatarUrl = !string.IsNullOrEmpty(info.AvatarUrl) ? info.AvatarUrl : (media.Avatar ?? ""),
                CoverUrl = !string.IsNullOrEmpty(info.CoverUrl) ? info.CoverUrl : (media.Cover ?? ""),
                ViewType = string.IsNullOrEmpty(media.Projection) ? DetectProjection(info.Title, info.Description) : media.Projection,
                StereoMode = string.IsNullOrEmpty(media.Layout) ? (DetectNative3D(info.Title, info.Description, out string sm) ? sm : "mono") : media.Layout,
                Seekable = true,
                BypassCache = true,
                AllowPcRtx3D = true,
                StartPositionMs = ugcStartMs,
                DurationSeconds = ugcDuration,
                AuthVersion = AuthVersion,
                Parts = info.Parts.Select(p => new PlaybackPartInfo
                {
                    Page = p.Page,
                    Cid = p.Cid,
                    EpisodeId = p.EpisodeId,
                    AvmFileId = 0,
                    Label = p.Label,
                    DurationSeconds = p.DurationSeconds,
                    Url = p.Url
                }).ToList()
            };

            // 1. Primary: WBI DASH PlayURL (fnval=4048, fourk=1, try_look only when guest, plus PiliPlus supplement fetch)
            JObject dashData = null;
            string dashErr = null;
            yield return FetchDashPlayUrl(info.Bvid, cid, preferredQuality, forceRefresh, (d, e) => { dashData = d; dashErr = e; });

            if (dashData != null && TryPopulateDashDescriptor(dashData, preferredQuality, descriptor))
            {
                done?.Invoke(descriptor);
                yield break;
            }

            // 2. Fallback: HTML5 durl PlayURL (qn=80, fnval=1, platform=html5) populating ALL durl[] segments!
            JObject durlData = null;
            string durlErr = null;
            yield return FetchDurlPlayUrl(info.Bvid, cid, (d, e) => { durlData = d; durlErr = e; });

            if (durlData != null && TryPopulateDurlDescriptor(durlData, descriptor))
            {
                done?.Invoke(descriptor);
                yield break;
            }

            descriptor.Error = !string.IsNullOrEmpty(durlErr) ? durlErr
                : !string.IsNullOrEmpty(dashErr) ? dashErr
                : "B站暂未返回可用的播放地址";
            done?.Invoke(descriptor);
        }

        IEnumerator ResolvePgcSourceDescriptor(
            CatalogMedia media,
            ViewInfo info,
            int explicitPartPage,
            long requestedEpId,
            string preferredQuality,
            bool forceRefresh,
            Action<PlaybackSourceDescriptor> done)
        {
            PlaybackPartInfo activePart = null;
            if (explicitPartPage > 0 && requestedEpId <= 0 && info.Parts.Count > 0)
            {
                if (explicitPartPage > info.Parts.Count)
                {
                    done?.Invoke(new PlaybackSourceDescriptor { Source = "bilibili", IsPgc = true, Error = "分集列表已变化，请重新选集" });
                    yield break;
                }
                activePart = info.Parts[explicitPartPage - 1];
            }
            else if (requestedEpId > 0)
            {
                activePart = info.Parts.FirstOrDefault(p => p.EpisodeId == requestedEpId);
                if (activePart == null)
                {
                    done?.Invoke(new PlaybackSourceDescriptor
                    {
                        Source = "bilibili",
                        IsPgc = true,
                        BilibiliEpisodeId = requestedEpId,
                        BilibiliSeasonId = info.SeasonId,
                        Title = !string.IsNullOrEmpty(info.Title) ? info.Title : (media?.Title ?? ("ep" + requestedEpId)),
                        Error = $"未找到指定的番剧分集 (ep{requestedEpId})"
                    });
                    yield break;
                }
            }
            if (activePart == null && media != null && media.BilibiliCid > 0)
                activePart = info.Parts.FirstOrDefault(p => p.Cid == media.BilibiliCid);
            if (activePart == null && media?.BilibiliCid > 0)
                activePart = info.Parts.FirstOrDefault(p => p.Cid == media.BilibiliCid);
            if (activePart == null && info.ActiveEpId > 0)
                activePart = info.Parts.FirstOrDefault(p => p.EpisodeId == info.ActiveEpId);
            if (activePart == null && info.Parts.Count > 0)
                activePart = info.Parts[0];

            long epId = activePart != null && activePart.EpisodeId > 0 ? activePart.EpisodeId : info.ActiveEpId;
            long cid = activePart != null && activePart.Cid > 0 ? activePart.Cid : info.DefaultCid;
            int clampedPage = activePart != null && activePart.Page > 0 ? activePart.Page : 1;

            long aid = info.Aid;
            string bvid = info.Bvid ?? "";
            if (epId > 0 && info.EpisodeMeta.TryGetValue(epId, out var meta))
            {
                aid = meta.aid;
                bvid = meta.bvid;
            }

            if (epId <= 0 || cid <= 0)
            {
                done?.Invoke(new PlaybackSourceDescriptor
                {
                    Source = "bilibili",
                    IsPgc = true,
                    BilibiliEpisodeId = epId,
                    BilibiliSeasonId = info.SeasonId,
                    Title = !string.IsNullOrEmpty(info.Title) ? info.Title : (media.Title ?? ""),
                    Error = "番剧缺少有效的分集或 cid"
                });
                yield break;
            }

            double pgcDuration = (activePart != null && activePart.DurationSeconds > 0) ? activePart.DurationSeconds : info.DurationSeconds;
            long pgcStartMs = 0L;
            if (media != null && media.ResumeSeconds > 0.5 && !(pgcDuration > 2d && media.ResumeSeconds >= pgcDuration - 2d))
            {
                bool matchesResumeEp = media.BilibiliCid > 0
                    ? cid == media.BilibiliCid
                    : (requestedEpId > 0 ? epId == requestedEpId : explicitPartPage <= 0);
                if (matchesResumeEp)
                    pgcStartMs = (long)Math.Round(media.ResumeSeconds * 1000d);
            }

            var descriptor = new PlaybackSourceDescriptor
            {
                ContentKey = $"bili:pgc:ep{epId}:cid{cid}",
                Source = "bilibili",
                Bvid = bvid,
                Aid = aid,
                Cid = cid,
                BilibiliEpisodeId = epId,
                BilibiliSeasonId = info.SeasonId,
                IsPgc = true,
                PartPage = clampedPage,
                PartLabel = activePart?.Label ?? $"第{clampedPage}话",
                Title = !string.IsNullOrEmpty(info.Title) ? info.Title : (media.Title ?? ("ep" + epId)),
                Author = !string.IsNullOrEmpty(info.Author) ? info.Author : (media.Author ?? "哔哩哔哩番剧"),
                CoverUrl = !string.IsNullOrEmpty(info.CoverUrl) ? info.CoverUrl : (media.Cover ?? ""),
                ViewType = string.IsNullOrEmpty(media.Projection) ? DetectProjection(info.Title, info.Description) : media.Projection,
                StereoMode = string.IsNullOrEmpty(media.Layout) ? (DetectNative3D(info.Title, info.Description, out string sm) ? sm : "mono") : media.Layout,
                Seekable = true,
                BypassCache = true,
                AllowPcRtx3D = true,
                StartPositionMs = pgcStartMs,
                DurationSeconds = pgcDuration,
                AuthVersion = AuthVersion,
                Parts = info.Parts.Select(p => new PlaybackPartInfo
                {
                    Page = p.Page,
                    Cid = p.Cid,
                    EpisodeId = p.EpisodeId,
                    PgcSection = p.PgcSection,
                    PgcPublishTime = p.PgcPublishTime,
                    AvmFileId = 0,
                    Label = p.Label,
                    DurationSeconds = p.DurationSeconds,
                    Url = p.Url
                }).ToList()
            };

            JObject pgcData = null;
            string pgcErr = null;
            yield return FetchPgcPlayUrl(descriptor, preferredQuality, forceRefresh, (d, e) => { pgcData = d; pgcErr = e; });

            if (pgcData != null && (TryPopulateDashDescriptor(pgcData, preferredQuality, descriptor) ||
                                    TryPopulateDurlDescriptor(pgcData, descriptor)))
            {
                if (IsPgcPreview(pgcData))
                    foreach (var option in descriptor.Qualities) option.Label += " 试看";
                done?.Invoke(descriptor);
                yield break;
            }

            descriptor.Error = !string.IsNullOrEmpty(pgcErr) ? pgcErr : "番剧暂未返回可用的播放地址（可能需要大会员或存在地区限制）";
            done?.Invoke(descriptor);
        }

        internal sealed class VideoShots
        {
            internal int Columns, Rows;
            internal int[] Seconds;
            internal string[] Sheets;

            internal string Locate(long ms, out Rect uv)
            {
                int target = (int)(ms / 1000);
                int index = Array.BinarySearch(Seconds, target);
                if (index < 0) index = Math.Max(0, ~index - 1);
                else while (index + 1 < Seconds.Length && Seconds[index + 1] == target) index++;
                int cell = index % (Columns * Rows);
                // The first image is top left. Unity UVs start at the bottom.
                uv = new Rect((cell % Columns) / (float)Columns, (Rows - 1 - cell / Columns) / (float)Rows,
                              1f / Columns, 1f / Rows);
                return Sheets[index / (Columns * Rows)];
            }
        }

        VideoShots lastShots;
        string lastShotsUrl;

        internal IEnumerator FetchVideoShots(string bvid, long cid, Action<VideoShots> done)
        {
            string url = ApiOrigin + "/x/player/videoshot?bvid=" + Uri.EscapeDataString(bvid) + "&cid=" + cid + "&index=1";
            if (lastShotsUrl == url && lastShots != null)
            {
                done(lastShots);
                yield break;
            }
            JObject response = null;
            yield return SendJsonGet(url, (json, _, _, _) => response = json, timeoutSec: 4);
            VideoShots shots = null;
            try
            {
                if ((int?)response?["code"] == 0 && response["data"] is JObject data)
                    shots = ParseVideoShots(data);
            }
            catch (Exception e) when (e is JsonException or InvalidCastException or ArgumentException or FormatException or OverflowException)
            {
                // An unavailable preview must leave normal playback and seeking intact.
            }
            if (shots != null)
            {
                lastShotsUrl = url;
                lastShots = shots;
            }
            done(shots);
        }

        VideoShots ParseVideoShots(JObject data)
        {
            int cols = (int?)data["img_x_len"] ?? 0, rows = (int?)data["img_y_len"] ?? 0;
            if (cols < 1 || cols > 20 || rows < 1 || rows > 20 ||
                data["index"] is not JArray times || times.Count < 1 || times.Count > 65536 ||
                data["image"] is not JArray images || images.Count < 1 || images.Count > 512) return null;
            // Bilibili pvdata always prefixes a leading placeholder 0 before the sampled timestamps.
            int skip = times.Count > 1 && (int)times[0] == 0 ? 1 : 0;
            var seconds = times.Skip(skip).Select(t => (int)t).ToArray();
            if (seconds.Length < 1 || seconds.Length > cols * rows * images.Count || seconds[0] < 0) return null;
            for (int i = 1; i < seconds.Length; i++)
                if (seconds[i] < seconds[i - 1]) return null;
            var sheets = new string[images.Count];
            string fixture = ResolvePreviewOrigin();
            for (int i = 0; i < images.Count; i++)
            {
                var url = NormalizeImageUrl((string)images[i]);
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
                    url.Contains("\\") || uri.Fragment.Length != 0) return null;
                if (string.IsNullOrEmpty(fixture) || uri.GetLeftPart(UriPartial.Authority) != fixture)
                {
                    if (uri.Scheme != "https" || !uri.IsDefaultPort ||
                        !uri.Host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase)) return null;
                    // Newer sheets can decode to 49 MiB. Request a smaller grid before decoding on Quest.
                    if (uri.Query.Length == 0 && ((int?)data["img_x_size"] ?? 0) > 160)
                        url += "@" + (cols * 160) + "w_" + (rows * 90) + "h.jpg";
                }
                sheets[i] = url;
            }
            return new VideoShots { Columns = cols, Rows = rows, Seconds = seconds, Sheets = sheets };
        }

        internal static UnityWebRequest RequestVideoSheet(string url)
        {
            var request = UnityWebRequestTexture.GetTexture(url, nonReadable: true);
            request.SetRequestHeader("Referer", DefaultReferer);
            request.SetRequestHeader("User-Agent", DefaultUserAgent);
            return request;
        }

        IEnumerator FetchViewInfo(string uriOrId, Action<ViewInfo, string> done, bool music = false)
        {
            string bvid = "";
            string aidStr = "";
            var bvMatch = BvRe.Match(uriOrId ?? "");
            if (bvMatch.Success) bvid = bvMatch.Groups[1].Value;
            else
            {
                var avMatch = AvRe.Match(uriOrId ?? "");
                if (avMatch.Success) aidStr = avMatch.Groups[1].Value;
            }
            if (string.IsNullOrEmpty(bvid) && string.IsNullOrEmpty(aidStr))
            {
                done?.Invoke(null, "无法识别 B站视频 BV/av 编号");
                yield break;
            }

            int auth = AuthVersion;
            string cacheKey = $"{auth}|{(string.IsNullOrEmpty(bvid) ? "av" + aidStr : bvid)}";
            if (music) cacheKey += "|music";
            if (viewCache.TryGetValue(cacheKey, out var cached) &&
                (Time.unscaledTime - cached.fetchedAt) < ViewCacheTtlSeconds)
            {
                done?.Invoke(cached.info, null);
                yield break;
            }

            void Complete(ViewInfo value)
            {
                if (viewCache.Count > 128) viewCache.Clear();
                viewCache[cacheKey] = (Time.unscaledTime, value);
                done?.Invoke(value, null);
            }

            string query = !string.IsNullOrEmpty(bvid) ? "bvid=" + Uri.EscapeDataString(bvid) : "aid=" + Uri.EscapeDataString(aidStr);
            JObject json = null;
            long httpCode = 0;
            void Receive(JObject body, long status, List<string> _, string __) { json = body; httpCode = status; }

            // Full views can embed the entire UGC season and exceed Android's 2 MiB response limit.
            bool needView = !music;
            if (music)
            {
                yield return SendJsonGet(ApiOrigin + "/x/player/pagelist?" + query + "&jsonp=jsonp", Receive);
                if (auth != AuthVersion) yield break;
                bool hasCode = TryReadInt(json?["code"], out int status);
                if (hasCode && status == 0 && json["data"] is JArray parts)
                {
                    var album = new ViewInfo { Bvid = bvid };
                    AddVideoParts(album, parts);
                    album.DefaultCid = album.Parts.Find(p => p.Cid > 0)?.Cid ?? 0;
                    if (album.DefaultCid > 0) { Complete(album); yield break; }
                }
                // Retry missing or malformed directories, not login, rate limit or deleted-video errors.
                needView = httpCode is 404 or >= 500 || (httpCode == 200 && (!hasCode || status == 0));
            }
            if (needView)
                yield return SendJsonGet(ApiOrigin + "/x/web-interface/view?" + query, Receive);
            if (json == null)
            {
                done?.Invoke(null, FormatNetworkError(httpCode, "查询 B站视频信息失败"));
                yield break;
            }
            int code = int.TryParse(json["code"]?.ToString(), out int value) ? value : -1;
            var data = json["data"] as JObject;
            if (code != 0 || data == null)
            {
                string msg = TryReadString(json["message"], $"code={code}");
                done?.Invoke(null, music && code == -404 ? FavoriteMusic.Unavailable : "B站视频不可用：" + msg);
                yield break;
            }

            string resolvedBvid = ((string)data["bvid"] ?? bvid).Trim();
            long aid = (long?)data["aid"] ?? 0L;
            long defaultCid = (long?)data["cid"] ?? 0L;
            long redirectEpId = 0L;
            string redirectUrl = ((string)data["redirect_url"] ?? "").Trim();
            if (!string.IsNullOrEmpty(redirectUrl))
            {
                var redMatch = RedirectEpRe.Match(redirectUrl);
                if (redMatch.Success && long.TryParse(redMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedRedEp) && parsedRedEp > 0)
                    redirectEpId = parsedRedEp;
            }

            var owner = data["owner"] as JObject;
            var info = new ViewInfo
            {
                Bvid = resolvedBvid,
                Aid = aid,
                DefaultCid = defaultCid,
                RedirectEpId = redirectEpId,
                Title = StripHtmlTags((string)data["title"] ?? resolvedBvid),
                Author = ((string)owner?["name"] ?? "B站UP主").Trim(),
                AuthorMid = TryReadLong(owner?["mid"], out long ownerMid) ? ownerMid : 0L,
                CoverUrl = NormalizeImageUrl((string)data["pic"]),
                AvatarUrl = NormalizeImageUrl((string)owner?["face"] ?? (string)data["pic"]),
                DurationSeconds = ParseDuration(data["duration"]),
                Description = (string)data["desc"] ?? "",
                Stats = ParseArchiveStats(data["stat"] as JObject, data)
            };

            AddVideoParts(info, data["pages"] as JArray);
            Complete(info);
        }

        static void AddVideoParts(ViewInfo info, JArray pages)
        {
            if (pages != null && pages.Count > 0)
            {
                for (int i = 0; i < pages.Count; i++)
                {
                    if (pages[i] is not JObject pObj) continue;
                    if (!int.TryParse(pObj["page"]?.ToString(), out int pNo) || pNo <= 0) pNo = i + 1;
                    long.TryParse(pObj["cid"]?.ToString(), out long pCid);
                    string partTitle = StripHtmlTags(TryReadString(pObj["part"]));
                    double pDur = ParseDuration(pObj["duration"]);
                    // Store clean partTitle without prepending "P{pNo} " so VideoPlayerManager.FormatOnlinePartLabel never double-prefixes.
                    // When partTitle is empty on multi-P videos, leave Label empty so FormatOnlinePartLabel renders "P{pNo}" instead of "P{pNo} P{pNo}".
                    string label = string.IsNullOrWhiteSpace(partTitle)
                        ? (pages.Count == 1 ? $"P{pNo}" : "")
                        : partTitle;
                    info.Parts.Add(new PlaybackPartInfo
                    {
                        Page = pNo,
                        Cid = pCid,
                        AvmFileId = 0,
                        Label = label,
                        DurationSeconds = pDur > 0 ? pDur : info.DurationSeconds,
                        Url = $"https://www.bilibili.com/video/{info.Bvid}" + (pNo > 1 ? $"?p={pNo}" : "")
                    });
                }
            }
            else if (info.DefaultCid > 0)
            {
                info.Parts.Add(new PlaybackPartInfo
                {
                    Page = 1,
                    Cid = info.DefaultCid,
                    AvmFileId = 0,
                    Label = "P1",
                    DurationSeconds = info.DurationSeconds,
                    Url = "https://www.bilibili.com/video/" + info.Bvid
                });
            }
        }

        IEnumerator FetchPgcSeasonInfo(long epId, long seasonId, Action<ViewInfo, string> done)
        {
            if (epId <= 0 && seasonId <= 0)
            {
                done?.Invoke(null, "缺少番剧 ep_id 或 season_id");
                yield break;
            }

            string cacheKey = $"{AuthVersion}|pgc|{(epId > 0 ? "ep" + epId : "ss" + seasonId)}";
            if (viewCache.TryGetValue(cacheKey, out var cached) &&
                (Time.unscaledTime - cached.fetchedAt) < ViewCacheTtlSeconds)
            {
                done?.Invoke(cached.info, null);
                yield break;
            }

            string query = epId > 0
                ? "ep_id=" + epId.ToString(CultureInfo.InvariantCulture)
                : "season_id=" + seasonId.ToString(CultureInfo.InvariantCulture);

            JObject json = null;
            long httpCode = 0;
            yield return SendJsonGet(ApiOrigin + "/pgc/view/web/season?" + query, (j, c, _, __) => { json = j; httpCode = c; });

            if (json == null)
            {
                done?.Invoke(null, FormatNetworkError(httpCode, "查询 B站番剧信息失败"));
                yield break;
            }
            int code = (int?)json["code"] ?? -1;
            var result = json["result"] as JObject ?? json["data"] as JObject;
            if (code != 0 || result == null)
            {
                string msg = (string)json["message"] ?? $"code={code}";
                done?.Invoke(null, "番剧不可用：" + msg);
                yield break;
            }

            long resolvedSeasonId = (long?)result["season_id"] ?? seasonId;
            var upInfo = result["up_info"] as JObject;
            string seasonTitle = StripHtmlTags((string)result["season_title"] ?? (string)result["title"] ?? "");
            string author = ((string)upInfo?["uname"] ?? "哔哩哔哩番剧").Trim();
            string cover = NormalizeImageUrl((string)result["cover"]);
            string avatar = NormalizeImageUrl((string)upInfo?["avatar"] ?? (string)result["cover"]);
            string evaluate = (string)result["evaluate"] ?? "";

            var pgcStatObj = result["stat"] as JObject;
            var pgcRatingObj = result["rating"] as JObject;
            var pgcStats = new BilibiliMediaStats
            {
                IsPgc = true,
                Views = ReadStatCount(pgcStatObj?["views"]),
                Danmaku = ReadStatCount(pgcStatObj?["danmakus"]),
                Replies = ReadStatCount(pgcStatObj?["reply"]),
                Likes = ReadStatCount(pgcStatObj?["likes"]),
                Coins = ReadStatCount(pgcStatObj?["coins"]),
                Favorites = ReadStatCount(pgcStatObj?["favorites"] ?? pgcStatObj?["favorite"]),
                Shares = ReadStatCount(pgcStatObj?["share"]),
                ScoreText = TryReadString(pgcRatingObj?["score"]).Trim()
            };
            var info = new ViewInfo
            {
                IsPgc = true,
                SeasonId = resolvedSeasonId,
                Title = string.IsNullOrEmpty(seasonTitle) ? (epId > 0 ? "ep" + epId : "ss" + resolvedSeasonId) : seasonTitle,
                Author = string.IsNullOrEmpty(author) ? "哔哩哔哩番剧" : author,
                CoverUrl = cover,
                AvatarUrl = avatar,
                Description = evaluate,
                Stats = pgcStats.HasAny ? pgcStats : null
            };

            void AppendPgcEpisodes(JArray epArray, string sectionTitle, bool inlineExtras = false)
            {
                if (epArray == null) return;
                for (int i = 0; i < epArray.Count; i++)
                {
                    if (epArray[i] is not JObject epObj) continue;
                    // /season mixes trailers into episodes, sometimes with exactly
                    // the same number and long_title as the full-length episode.
                    int sectionType = (int?)epObj["section_type"] ?? 0;
                    bool trailer = sectionType == 1 || (string)epObj["badge"] == "预告";
                    if (sectionTitle == null && (trailer || sectionType > 0) != inlineExtras) continue;
                    string group = sectionTitle ?? (trailer ? "预告" : inlineExtras ? "花絮" : "");
                    long eId = (long?)epObj["id"] ?? (long?)epObj["ep_id"] ?? 0L;
                    long eCid = (long?)epObj["cid"] ?? 0L;
                    long eAid = (long?)epObj["aid"] ?? 0L;
                    string eBvid = ((string)epObj["bvid"] ?? "").Trim();
                    if (eId <= 0 || eCid <= 0 || info.EpisodeMeta.ContainsKey(eId)) continue;

                    string epNoTitle = StripHtmlTags((string)epObj["title"] ?? "");
                    string longTitle = StripHtmlTags((string)epObj["long_title"] ?? "");
                    string showTitle = StripHtmlTags((string)epObj["show_title"] ?? "");
                    if (int.TryParse(epNoTitle, out _)) epNoTitle = $"第{epNoTitle}集";
                    string label;
                    if (!string.IsNullOrWhiteSpace(showTitle))
                        label = showTitle;
                    else if (!string.IsNullOrEmpty(epNoTitle) && !string.IsNullOrEmpty(longTitle))
                        label = $"{epNoTitle} {longTitle}";
                    else if (!string.IsNullOrEmpty(longTitle))
                        label = longTitle;
                    else if (!string.IsNullOrEmpty(epNoTitle))
                        label = epNoTitle;
                    else
                        label = $"第{info.Parts.Count + 1}话";

                    if (!string.IsNullOrEmpty(group) &&
                        !label.StartsWith(group, StringComparison.OrdinalIgnoreCase))
                    {
                        label = $"{group} · {label}";
                    }

                    double rawDur = ParseDuration(epObj["duration"]);
                    // Bilibili /pgc/view/web/season returns duration in milliseconds (e.g. 1440000 for 24m).
                    double epDurSec = rawDur > 10000d ? rawDur / 1000d : rawDur;

                    info.Parts.Add(new PlaybackPartInfo
                    {
                        Page = info.Parts.Count + 1,
                        Cid = eCid,
                        EpisodeId = eId,
                        PgcSection = group,
                        PgcPublishTime = TryReadLong(epObj["pub_time"], out long published) ? published : 0L,
                        AvmFileId = 0,
                        Label = label,
                        DurationSeconds = epDurSec,
                        Url = $"https://www.bilibili.com/bangumi/play/ep{eId}"
                    });
                    info.EpisodeMeta[eId] = (eAid, eBvid);

                    if (epId > 0 && eId == epId)
                    {
                        info.ActiveEpId = eId;
                        info.DefaultCid = eCid;
                        info.Aid = eAid;
                        info.Bvid = eBvid;
                        info.DurationSeconds = epDurSec;
                        string epCover = NormalizeImageUrl((string)epObj["cover"]);
                        if (string.IsNullOrEmpty(info.CoverUrl) && !string.IsNullOrEmpty(epCover))
                            info.CoverUrl = epCover;
                    }
                }
            }

            AppendPgcEpisodes(result["episodes"] as JArray, null);
            AppendPgcEpisodes(result["episodes"] as JArray, null, inlineExtras: true);
            if (result["section"] is JArray sections)
            {
                for (int s = 0; s < sections.Count; s++)
                {
                    if (sections[s] is not JObject secObj) continue;
                    string secTitle = StripHtmlTags((string)secObj["title"] ?? "").Trim();
                    AppendPgcEpisodes(secObj["episodes"] as JArray, string.IsNullOrEmpty(secTitle) ? "花絮" : secTitle);
                }
            }

            if (info.Parts.Count == 0)
            {
                done?.Invoke(null, "该番剧暂无可播放分集");
                yield break;
            }

            if (epId > 0 && !info.EpisodeMeta.ContainsKey(epId))
            {
                done?.Invoke(null, $"未找到指定的番剧分集 (ep{epId})");
                yield break;
            }
            if (epId <= 0 && info.ActiveEpId <= 0)
            {
                var first = info.Parts[0];
                info.ActiveEpId = first.EpisodeId;
                info.DefaultCid = first.Cid;
                info.DurationSeconds = first.DurationSeconds;
                if (info.EpisodeMeta.TryGetValue(first.EpisodeId, out var firstMeta))
                {
                    info.Aid = firstMeta.aid;
                    info.Bvid = firstMeta.bvid;
                }
            }

            if (viewCache.Count > 128) viewCache.Clear();
            viewCache[cacheKey] = (Time.unscaledTime, info);
            if (epId <= 0 && info.ActiveEpId > 0)
                viewCache[$"{AuthVersion}|pgc|ep{info.ActiveEpId}"] = (Time.unscaledTime, info);
            done?.Invoke(info, null);
        }

        static Dictionary<string, string> BuildDashPlayUrlParams(int qn, bool includeTryLook)
        {
            var q = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["qn"] = qn.ToString(CultureInfo.InvariantCulture),
                ["fourk"] = "1",
                ["fnval"] = DashFnvalFull,
                ["fnver"] = "0",
                ["voice_balance"] = "0",
                ["gaia_source"] = "pre-load",
                ["isGaiaAvoided"] = "true",
                ["web_location"] = "1315873"
            };
            // PiliPlus / yt-dlp rule: try_look=1 is strictly for guest 1080P trial and must NEVER be sent when logged in.
            if (includeTryLook)
                q["try_look"] = "1";
            return q;
        }

        bool IsPlayableDashVideoObj(JObject vObj)
        {
            if (vObj == null) return false;
            int qn = (int?)vObj["id"] ?? 0;
            if (qn == 126) return false;
            int codecId = (int?)vObj["codecid"] ?? 0;
            string codecs = ((string)vObj["codecs"] ?? "").Trim();
            return IsQuestDecodableVideoCodec(codecId, codecs) && CollectMediaUrls(vObj).Count > 0;
        }

        List<int> FindSupplementQualitiesToFetch(JObject data)
        {
            var result = new List<int>(2);
            if (!LoggedIn || data == null) return result;
            var dash = data["dash"] as JObject;
            var videoArr = dash?["video"] as JArray;
            if (videoArr == null || videoArr.Count == 0) return result;

            var presentPlayableIds = new HashSet<int>();
            int highestReturned = 0;
            foreach (var vObj in videoArr.OfType<JObject>())
            {
                int id = (int?)vObj["id"] ?? 0;
                if (id > highestReturned) highestReturned = id;
                if (id == 120 && BelowRequestedResolution("4k", (int?)vObj["width"] ?? 0, (int?)vObj["height"] ?? 0))
                    continue;
                if (id > 0 && IsPlayableDashVideoObj(vObj))
                    presentPlayableIds.Add(id);
            }

            var supportedIds = new HashSet<int>();
            if (data["support_formats"] is JArray sfArr)
            {
                foreach (var sf in sfArr.OfType<JObject>())
                {
                    int q = (int?)sf["quality"] ?? 0;
                    if (q > 0) supportedIds.Add(q);
                }
            }
            var acceptIds = new HashSet<int>();
            if (data["accept_quality"] is JArray aqArr)
            {
                foreach (var tok in aqArr)
                {
                    int q = (int?)tok ?? 0;
                    if (q > 0) acceptIds.Add(q);
                }
            }

#if ABPLAYER_PICO
            int[] preferredTargets = { 125, 129, 120, 116, 112 };
            const int maxSupplements = 3;
#else
            int[] preferredTargets = { 120, 116, 112 };
            const int maxSupplements = 2;
#endif
            for (int i = 0; i < preferredTargets.Length && result.Count < maxSupplements; i++)
            {
                int candidate = preferredTargets[i];
                bool advertised = supportedIds.Contains(candidate) || acceptIds.Contains(candidate);
                if (!advertised || presentPlayableIds.Contains(candidate)) continue;
                bool vipPrimary = candidate == 120
#if ABPLAYER_PICO
                    || candidate == 125 || candidate == 129
#endif
                    ;
                // Avoid wasting calls for verified non-VIP accounts unless Bilibili itself returned a higher tier or explicitly listed it in accept_quality.
                bool allowedForAccount = candidate < highestReturned ||
                                         acceptIds.Contains(candidate) ||
                                         ((IsVip || !SessionVerified) && vipPrimary);
                if (allowedForAccount)
                    result.Add(candidate);
            }
            return result;
        }

        void MergeSupplementDashVideos(JObject targetData, JObject supplementData)
        {
            var targetDash = targetData?["dash"] as JObject;
            var supDash = supplementData?["dash"] as JObject;
            if (targetDash == null || supDash == null) return;

            var targetVideos = targetDash["video"] as JArray;
            var supVideos = supDash["video"] as JArray;
            if (targetVideos != null && supVideos != null)
            {
                // A CDN retry must stay on the same encode. Different representations
                // can share a quality ID and codec, even within the same episode.
                static (int, int, int, int, long) Representation(JObject track) =>
                    ((int?)track["id"] ?? 0, (int?)track["codecid"] ?? 0, (int?)track["width"] ?? 0,
                     (int?)track["height"] ?? 0, (long?)track["bandwidth"] ?? 0L);
                var indexByKey = new Dictionary<(int, int, int, int, long), int>();
                for (int idx = 0; idx < targetVideos.Count; idx++)
                {
                    if (targetVideos[idx] is not JObject vObj) continue;
                    var key = Representation(vObj);
                    if (!indexByKey.TryGetValue(key, out int prevIdx) ||
                        !IsPlayableDashVideoObj(targetVideos[prevIdx] as JObject))
                    {
                        indexByKey[key] = idx;
                    }
                }
                foreach (var vObj in supVideos.OfType<JObject>())
                {
                    var key = Representation(vObj);
                    if (!indexByKey.TryGetValue(key, out int existingIdx))
                    {
                        indexByKey[key] = targetVideos.Count;
                        targetVideos.Add(vObj.DeepClone());
                        continue;
                    }
                    var existing = targetVideos[existingIdx] as JObject;
                    bool existingPlayable = IsPlayableDashVideoObj(existing);
                    bool supPlayable = IsPlayableDashVideoObj(vObj);
                    if (!existingPlayable && supPlayable)
                    {
                        targetVideos[existingIdx] = vObj.DeepClone();
                    }
                    else if (existingPlayable && supPlayable)
                    {
                        var existingUrls = new HashSet<string>(CollectMediaUrls(existing), StringComparer.Ordinal);
                        var supUrls = CollectMediaUrls(vObj);
                        var backupArr = existing["backupUrl"] as JArray;
                        for (int u = 0; u < supUrls.Count; u++)
                        {
                            if (existingUrls.Add(supUrls[u]))
                            {
                                if (backupArr == null)
                                {
                                    backupArr = new JArray();
                                    existing["backupUrl"] = backupArr;
                                }
                                backupArr.Add(supUrls[u]);
                            }
                        }
                    }
                }
            }

            if ((targetDash["audio"] is not JArray tAudio || tAudio.Count == 0) &&
                supDash["audio"] is JArray sAudio && sAudio.Count > 0)
            {
                targetDash["audio"] = sAudio.DeepClone();
            }
            if (!HasPlayableDashAudioSection(targetDash["dolby"]) && HasPlayableDashAudioSection(supDash["dolby"]))
            {
                targetDash["dolby"] = supDash["dolby"].DeepClone();
            }
            if (!HasPlayableDashAudioSection(targetDash["flac"]) && HasPlayableDashAudioSection(supDash["flac"]))
            {
                targetDash["flac"] = supDash["flac"].DeepClone();
            }
        }

        bool HasPlayableDashAudioSection(JToken section)
        {
            if (section is not JObject obj) return false;
            var audio = obj["audio"];
            if (audio is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JObject item && CollectMediaUrls(item).Count > 0)
                        return true;
                }
                return false;
            }
            return audio is JObject single && CollectMediaUrls(single).Count > 0;
        }

        static JObject UnwrapPgcPlayInfo(JObject json)
        {
            if (json == null) return null;
            var wrapper = json["data"] as JObject;
            if (wrapper?["video_info"] is not JObject && json["result"] is JObject result)
                wrapper = result;
            var info = wrapper?["video_info"] as JObject ?? wrapper;
            if (info != null && (IsPgcPreview(wrapper) || (string)wrapper["play_video_type"] == "preview"))
                info["is_preview"] = 1;
            return info;
        }

        static bool IsPgcPreview(JObject info) =>
            info?["is_preview"]?.ToString() is "1" or "True" or "true" ||
            (info?["accept_description"] as JArray)?.Values<string>().Contains("试看") == true;

        bool HasPlayableDurlTrack(JObject info)
        {
            if (info?["durl"] is not JArray durl || durl.Count == 0)
                return false;
            for (int i = 0; i < durl.Count; i++)
            {
                if (durl[i] is JObject seg && CollectMediaUrls(seg).Count > 0)
                    return true;
            }
            return false;
        }

        JObject CachedDash(string key, bool request4k)
        {
            JObject Fresh(string k) => dashCache.TryGetValue(k, out var entry) &&
                Time.unscaledTime - entry.fetchedAt < PlayUrlCacheTtlSeconds ? entry.data : null;

            // A 120-only response must not replace the automatic selection. Keep
            // the CID at the end of both keys for InvalidateDashCache.
            if (!request4k) return Fresh(key);
            var standard = Fresh("120|" + key);
            if (IsStandard4k(BestDashTrack(standard, "4k"))) return standard;
            var shared = Fresh(key);
            return IsStandard4k(BestDashTrack(shared, "4k")) ? shared : null;
        }

        IEnumerator FetchDashPlayUrl(string bvid, long cid, string preferredQuality, bool forceRefresh, Action<JObject, string> done, bool audioOnly = false)
        {
            bool request4k = MyVulkanSurfacePlugin.NormalizeQualityKey(preferredQuality) is "4k" or "120";
            string cacheKey = $"{AuthVersion}|{bvid}|{cid}";
            if (!forceRefresh && CachedDash(cacheKey, request4k) is JObject cached)
            {
                done?.Invoke(cached, null);
                yield break;
            }

            var qParams = BuildDashPlayUrlParams(LoggedIn && !request4k ? 127 : 120, includeTryLook: !LoggedIn);
            qParams["bvid"] = bvid;
            qParams["cid"] = cid.ToString(CultureInfo.InvariantCulture);

            JObject json = null;
            long httpCode = 0;
            yield return GetWbiJson("/x/player/wbi/playurl", "/x/player/playurl", qParams,
                (j, c) => { json = j; httpCode = c; });

            if (json == null)
            {
                done?.Invoke(null, FormatNetworkError(httpCode, "B站取流接口无响应"));
                yield break;
            }
            int code = (int?)json["code"] ?? -1;
            var data = json["data"] as JObject;
            if (code != 0 || data == null)
            {
                done?.Invoke(null, audioOnly && code == -404 ? FavoriteMusic.Unavailable :
                    $"B站取流返回错误 ({code}: {(string)json["message"] ?? ""})");
                yield break;
            }

            // Music needs no supplemental video qualities and must not cache a partial video result.
            if (audioOnly)
            {
                done?.Invoke(data, null);
                yield break;
            }

            // PiliPlus-style supplement fetch: if Bilibili returned DV/HDR/8K (or higher tier) while omitting 4K SDR (qn=120)
            // despite advertising it in support_formats / accept_quality, issue a targeted request with qn=120 and merge.
            var supplementQns = FindSupplementQualitiesToFetch(data);
            if (request4k) supplementQns.Remove(120); // Already requested this representation.
            for (int i = 0; i < supplementQns.Count; i++)
            {
                var supParams = BuildDashPlayUrlParams(supplementQns[i], includeTryLook: false);
                supParams["bvid"] = bvid;
                supParams["cid"] = cid.ToString(CultureInfo.InvariantCulture);
                JObject supJson = null;
                yield return GetWbiJson("/x/player/wbi/playurl", "/x/player/playurl", supParams,
                    (j, _) => supJson = j);
                if (supJson != null && ((int?)supJson["code"] ?? -1) == 0 && supJson["data"] is JObject supData)
                    MergeSupplementDashVideos(data, supData);
            }

            if (data["dash"] is JObject)
            {
                if (dashCache.Count > 64) dashCache.Clear();
                dashCache[request4k ? "120|" + cacheKey : cacheKey] = (Time.unscaledTime, data);
            }
            done?.Invoke(data, null);
        }

        IEnumerator FetchPgcPlayUrlOnce(int route, PlaybackSourceDescriptor episode, int qn, bool includeTryLook, Action<JObject, int, string, long> done)
        {
            var qParams = BuildDashPlayUrlParams(qn, includeTryLook);
            qParams["ep_id"] = episode.BilibiliEpisodeId.ToString(CultureInfo.InvariantCulture);
            qParams["cid"] = episode.Cid.ToString(CultureInfo.InvariantCulture);
            if (episode.BilibiliSeasonId > 0)
                qParams["season_id"] = episode.BilibiliSeasonId.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(episode.Bvid)) qParams["bvid"] = episode.Bvid;

            JObject json = null;
            long httpCode = 0;
            if (route == 0)
            {
                // PiliPlus primary OGV endpoint (/ogv/player/playview)
                qParams["biz_type"] = "ogv";
                qParams["scene"] = "normal";
                qParams["from_client"] = "BROWSER";
                qParams["drm_tech_type"] = "0";
                qParams["app_id"] = "100";
                yield return GetWbiJson("/ogv/player/playview", null, qParams, (j, c) => { json = j; httpCode = c; });
            }
            else if (route == 1)
            {
                // PiliPlus / yt-dlp secondary PGC v2 endpoint
                yield return GetWbiJson("/pgc/player/web/v2/playurl", null, qParams, (j, c) => { json = j; httpCode = c; });
            }
            else
            {
                // Legacy PGC v1 fallback
                var sorted = new SortedDictionary<string, string>(qParams, StringComparer.Ordinal);
                string query = BilibiliWbiSigner.BuildEncodedQuery(sorted, filterWbiChars: false);
                string url = ApiOrigin + "/pgc/player/web/playurl?" + query;
                yield return SendJsonGet(url, (j, c, _, __) => { json = j; httpCode = c; });
            }

            int apiCode = (int?)json?["code"] ?? -1;
            string apiMsg = (string)json?["message"] ?? "";
            JObject info = apiCode == 0 ? UnwrapPgcPlayInfo(json) : null;
            done?.Invoke(info, apiCode, apiMsg, httpCode);
        }

        IEnumerator FetchPgcPlayUrl(PlaybackSourceDescriptor episode, string preferredQuality, bool forceRefresh, Action<JObject, string> done)
        {
            string preference = MyVulkanSurfacePlugin.NormalizeQualityKey(preferredQuality);
            bool request4k = preference == "4k" || preference == "120";
            bool check4k = LoggedIn && (IsVip || !SessionVerified) && (request4k || preference == "4k_hdr" || preference == "auto");
            string cacheKey = $"{AuthVersion}|pgc|{episode.BilibiliEpisodeId}|{episode.Cid}";
            if (!forceRefresh && CachedDash(cacheKey, request4k) is JObject cached &&
                (request4k || !check4k || !NeedsPgcUpgrade(cached, BestDashTrack(cached, preferredQuality), false)))
            {
                done?.Invoke(cached, null);
                yield break;
            }

            int initialQn = LoggedIn && !request4k ? 129 : 120;
            bool includeTryLook = !LoggedIn;
            JObject resolved = null;
            JObject durlFallback = null;
            JObject preview = null;
            int bestRank = -1;
            int winningRoute = -1;
            int lastCode = -1;
            string lastApiMsg = "";
            long lastHttpCode = 0;

            for (int route = 0; route < 3; route++)
            {
                JObject info = null;
                int apiCode = -1;
                string apiMsg = "";
                long httpCode = 0;
                yield return FetchPgcPlayUrlOnce(route, episode, initialQn, includeTryLook,
                    (r, c, m, h) => { info = r; apiCode = c; apiMsg = m; httpCode = h; });

                if (apiCode == -10403)
                {
                    lastCode = apiCode;
                    break;
                }
                // Keep responses intact. A preview and a whole episode can have the
                // same CID and quality IDs but different timelines and audio.
                var best = BestDashTrack(info, preferredQuality);
                bool durl = HasPlayableDurlTrack(info);
                if (IsPgcPreview(info) && (best != null || durl))
                {
                    preview ??= info;
                    if (!LoggedIn || (SessionVerified && !IsVip)) break;
                    continue;
                }
                if (best != null)
                {
                    // A standard 30 fps track wins over even a 60 fps enhancement
                    // from an earlier route when the user selected standard 4K.
                    bool standard = request4k && IsStandard4k(best);
                    if (standard || best.TierRank > bestRank)
                    {
                        resolved = info;
                        winningRoute = route;
                        bestRank = best.TierRank;
                    }
                    if (!check4k || !NeedsPgcUpgrade(info, best, request4k)) break;
                    initialQn = 120;
                    continue;
                }
                if (durl && durlFallback == null)
                    durlFallback = info;
                if (apiCode != -1 || lastCode == -1)
                {
                    lastCode = apiCode;
                    lastApiMsg = apiMsg;
                }
                if (httpCode != 0) lastHttpCode = httpCode;
            }

            if (resolved == null)
                resolved = durlFallback ?? preview;

            if (resolved == null)
            {
                string msg = lastCode == -10403
                    ? "当前番剧受地区或大会员限制"
                    : lastCode != -1
                        ? $"B站番剧取流失败 ({lastCode}: {lastApiMsg})"
                        : FormatNetworkError(lastHttpCode, "B站番剧取流接口无响应");
                done?.Invoke(null, msg);
                yield break;
            }

            if (winningRoute >= 0)
            {
                var supplementQns = FindSupplementQualitiesToFetch(resolved);
                if (request4k) supplementQns.Remove(120);
                for (int i = 0; i < supplementQns.Count; i++)
                {
                    JObject supInfo = null;
                    yield return FetchPgcPlayUrlOnce(winningRoute, episode, supplementQns[i], includeTryLook: false,
                        (r, _, __, ___) => supInfo = r);
                    if (supInfo != null && !IsPgcPreview(supInfo))
                        MergeSupplementDashVideos(resolved, supInfo);
                }
            }

            if (resolved["dash"] is JObject && !IsPgcPreview(resolved))
            {
                if (dashCache.Count > 64) dashCache.Clear();
                dashCache[request4k ? "120|" + cacheKey : cacheKey] = (Time.unscaledTime, resolved);
            }
            done?.Invoke(resolved, null);
        }

        IEnumerator FetchDurlPlayUrl(string bvid, long cid, Action<JObject, string> done)
        {
            var qParams = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(CultureInfo.InvariantCulture),
                ["qn"] = "80",
                ["fourk"] = "0",
                ["fnval"] = "1",
                ["platform"] = "html5",
                ["high_quality"] = "1"
            };
            JObject json = null;
            long httpCode = 0;
            yield return GetWbiJson("/x/player/wbi/playurl", "/x/player/playurl", qParams,
                (j, c) => { json = j; httpCode = c; });

            if (json == null)
            {
                done?.Invoke(null, FormatNetworkError(httpCode, "B站 durl 兜底取流失败"));
                yield break;
            }
            int code = (int?)json["code"] ?? -1;
            var data = json["data"] as JObject;
            if (code != 0 || data == null)
            {
                done?.Invoke(null, $"B站 durl 取流失败 ({code}: {(string)json["message"] ?? ""})");
                yield break;
            }
            done?.Invoke(data, null);
        }

        sealed class DashCandidate
        {
            public JObject Raw;
            public int Qn;
            public int Width;
            public int Height;
            public float Fps;
            public long Bandwidth;
            public int CodecId;
            public string Codecs = "";
            public string MimeType = "video/mp4";
            public string TierKey = "";
            public string TierLabel = "";
            public int TierRank;
            public int CodecPref;
            public bool IsHdr;
            public List<string> Urls = new();
        }

        static bool IsStandard4k(DashCandidate track) => track?.Qn == 120 && track.TierKey == "4k";

        static bool NeedsPgcUpgrade(JObject info, DashCandidate best, bool request4k)
        {
            if (best == null || IsPgcPreview(info)) return true;
            if (best.TierRank >= 800) return request4k && !IsStandard4k(best);
            // Older responses can omit the VIP tiers entirely when only the
            // guest rendition was supplied. Do not retry ordinary 1080p shows.
            return best.TierRank <= 300 ||
                   (info["accept_quality"] as JArray)?.Values<int>().Any(q => q == 120
#if ABPLAYER_PICO
                       || q == 125 || q == 129
#endif
                   ) == true ||
                   (info["support_formats"] as JArray)?.OfType<JObject>().Any(f =>
                   {
                       int q = (int?)f["quality"] ?? 0;
                       return q == 120
#if ABPLAYER_PICO
                           || q == 125 || q == 129
#endif
                           ;
                   }) == true;
        }

        DashCandidate BestDashTrack(JObject data, string preference)
        {
            if (data?["dash"] is not JObject dash || dash["video"] is not JArray tracks) return null;
            var tiers = OrderedDashTiers(tracks, preference, null);
            return tiers.Count == 0 ? null : SelectPreferredTier(tiers, preference);
        }

        List<DashCandidate> OrderedDashTiers(JArray videoArr, string preference, HashSet<int> returnedQualities)
        {
            var allVideos = new List<DashCandidate>();
            foreach (var vObj in videoArr.OfType<JObject>())
            {
                var urls = CollectMediaUrls(vObj);
                if (urls.Count == 0) continue;
                int qn = (int?)vObj["id"] ?? 0;
                returnedQualities?.Add(qn);
                if (qn == 126) continue;
                int w = (int?)vObj["width"] ?? 0;
                int h = (int?)vObj["height"] ?? 0;
                float fps = ParseFrameRate(vObj["frameRate"] ?? vObj["frame_rate"]);
                long bw = (long?)vObj["bandwidth"] ?? 0L;
                int codecId = (int?)vObj["codecid"] ?? 0;
                string codecs = ((string)vObj["codecs"] ?? "").Trim();
                string mime = ((string)vObj["mimeType"] ?? (string)vObj["mime_type"] ?? "video/mp4").Trim();
                if (!IsQuestDecodableVideoCodec(codecId, codecs)) continue;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
                if (!HasHardwareDecoder(codecId, codecs, w, h, fps, qn == 125 || qn == 129)) continue;
#endif

                ClassifyQualityTier(qn, w, h, fps, out string tierKey, out string tierLabel, out int tierRank);
                int codecPref = VideoCodecPreference(codecId, codecs, qn);
                allVideos.Add(new DashCandidate
                {
                    Raw = vObj,
                    Qn = qn,
                    Width = w,
                    Height = h,
                    Fps = fps,
                    Bandwidth = bw,
                    CodecId = codecId,
                    Codecs = codecs,
                    MimeType = string.IsNullOrEmpty(mime) ? "video/mp4" : mime,
                    TierKey = tierKey,
                    TierLabel = tierLabel,
                    TierRank = tierRank,
                    CodecPref = codecPref,
                    IsHdr = qn == 125 || qn == 129,
                    Urls = urls
                });
            }

#if ABPLAYER_PICO
            var videos = allVideos;
#else
            // Drop HDR (125) / HDR Vivid (129) when ordinary or enhanced SDR 4K is present.
            // Dolby Vision (qn=126 and dvh1/dvhe/dav1) is unconditionally excluded above so DV-only streams fall back cleanly.
            bool hasSdr4k = allVideos.Any(v => !v.IsHdr && v.TierKey == "4k");
            var videos = hasSdr4k
                ? allVideos.Where(v => v.Qn != 125 && v.Qn != 129).ToList()
                : allVideos;
#endif

            // Group by distinct TierKey (preserving 8K, 4K, 1080p60, 1080p, 720p60, 720p, 480p, 360p separately).
            // 120 is the explicit Bilibili 4K option. 122 is a separate SDR
            // enhancement that can have the same dimensions and a higher ID.
            bool hasStandard4k = videos.Any(IsStandard4k);
            bool manual4k = MyVulkanSurfacePlugin.NormalizeQualityKey(preference) is "4k" or "120";
            var bestByTier = new Dictionary<string, DashCandidate>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < videos.Count; i++)
            {
                var c = videos[i];
                if (c.Qn == 122)
                {
                    if (manual4k && hasStandard4k && c.TierKey == "4k") continue;
                    if (!hasStandard4k || c.TierKey != "4k") c.TierLabel += " 增强";
                }
                if (!bestByTier.TryGetValue(c.TierKey, out var cur) || IsBetterWithinTier(c, cur))
                    bestByTier[c.TierKey] = c;
            }

            return bestByTier.Values
                .OrderByDescending(c => c.TierRank)
                .ThenByDescending(c => c.Fps)
                .ThenByDescending(c => c.Bandwidth)
                .ToList();
        }

        bool TryPopulateDashDescriptor(JObject data, string preferredQuality, PlaybackSourceDescriptor descriptor)
        {
            if (data["dash"] is not JObject dash || dash["video"] is not JArray videoArr) return false;
            var returnedQualities = new HashSet<int>();
            var orderedTiers = OrderedDashTiers(videoArr, preferredQuality, returnedQualities);
            if (orderedTiers.Count == 0) return false;
            var bestAudio = PickBestDashAudio(dash, out var fallbackAacAudio);

            var qualityEntries = new List<(int rank, PlaybackQualityOption opt)>(orderedTiers.Count + 4);
            var presentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < orderedTiers.Count; i++)
            {
                var t = orderedTiers[i];
                presentKeys.Add(t.TierKey);
                qualityEntries.Add((t.TierRank, new PlaybackQualityOption
                {
                    Key = t.TierKey,
                    Label = t.TierLabel,
                    Qn = t.Qn,
                    Width = t.Width,
                    Height = t.Height,
                    Fps = t.Fps,
                    Available = true,
                    RequiresLogin = t.Qn >= 80,
                    RequiresVip = t.Qn >= 112
                }));
            }

            // Surface unavailable login/VIP quality tiers from support_formats & accept_quality (matching PiliPlus).
            // Skip QNs already present as playable tracks (e.g. a real 1080P HDR qn=125 must not create a phantom 4K HDR pill)
            // and never show a misleading "需要大会员" hint to an already-verified VIP account if a tier was still unobtainable.
            var advertisedUnavailable = new List<int>();
            if (data["support_formats"] is JArray supportFormats)
            {
                foreach (var sf in supportFormats.OfType<JObject>())
                {
                    int sfQn = (int?)sf["quality"] ?? 0;
                    if (sfQn >= 80 && !advertisedUnavailable.Contains(sfQn))
                        advertisedUnavailable.Add(sfQn);
                }
            }
            if (data["accept_quality"] is JArray acceptQualities)
            {
                foreach (var tok in acceptQualities)
                {
                    int aqQn = (int?)tok ?? 0;
                    if (aqQn >= 80 && !advertisedUnavailable.Contains(aqQn))
                        advertisedUnavailable.Add(aqQn);
                }
            }
            if (advertisedUnavailable.Count > 0)
            {
                for (int i = 0; i < advertisedUnavailable.Count; i++)
                {
                    int sfQn = advertisedUnavailable[i];
                    // HDR tags carry no resolution. Do not invent a VIP-only 4K option.
                    if (sfQn < 80 || sfQn == 122 || sfQn == 126 || sfQn == 125 || sfQn == 129 || returnedQualities.Contains(sfQn)) continue;
                    float estFps = (sfQn == 116 || sfQn == 74) ? 60f : 30f;
                    ClassifyQualityTier(sfQn, 0, 0, estFps, out string sfKey, out string sfLabel, out int sfRank);
                    if (!presentKeys.Add(sfKey)) continue;
                    qualityEntries.Add((sfRank, new PlaybackQualityOption
                    {
                        Key = sfKey,
                        Label = sfLabel,
                        Qn = sfQn,
                        Fps = estFps,
                        Available = false,
                        RequiresLogin = !LoggedIn,
                        RequiresVip = LoggedIn && !IsVip && sfQn >= 112
                    }));
                }
            }

            descriptor.Qualities.Clear();
            foreach (var entry in qualityEntries
                .OrderByDescending(e => e.rank)
                .ThenByDescending(e => e.opt.Available))
            {
                descriptor.Qualities.Add(entry.opt);
            }

            DashCandidate chosen = SelectPreferredTier(orderedTiers, preferredQuality);
            double dashDurationSec = ParseDuration(dash["duration"]);
            long timelengthMs = (long?)data["timelength"] ?? 0L;
            long durationMs = timelengthMs > 0
                ? timelengthMs
                : (long)Math.Round((dashDurationSec > 0 ? dashDurationSec : descriptor.DurationSeconds) * 1000d);
            if (durationMs > 0 && descriptor.DurationSeconds <= 0)
                descriptor.DurationSeconds = durationMs / 1000d;

            var mediaHeaders = CreateMediaHeaders();
            descriptor.ActiveQuality = chosen.TierKey;
            descriptor.MimeType = chosen.MimeType;
            descriptor.VideoTrack = new PlaybackTrackSpec
            {
                Urls = new List<string>(chosen.Urls),
                Headers = new Dictionary<string, string>(mediaHeaders, StringComparer.OrdinalIgnoreCase),
                MimeType = chosen.MimeType,
                Codec = chosen.Codecs,
                Width = chosen.Width,
                Height = chosen.Height,
                Fps = chosen.Fps,
                Bandwidth = chosen.Bandwidth,
                DurationMs = durationMs,
                CacheKey = "",
                BypassCache = true,
                StrictOriginHeaders = false
            };
            descriptor.AudioTrack = bestAudio != null
                ? new PlaybackTrackSpec
                {
                    Urls = new List<string>(bestAudio.Urls),
                    Headers = new Dictionary<string, string>(mediaHeaders, StringComparer.OrdinalIgnoreCase),
                    MimeType = bestAudio.MimeType,
                    Codec = bestAudio.Codecs,
                    Bandwidth = bestAudio.Bandwidth,
                    DurationMs = durationMs,
                    CacheKey = "",
                    BypassCache = true,
                    StrictOriginHeaders = false
                }
                : null;
            descriptor.FallbackAudioTrack = fallbackAacAudio != null
                ? new PlaybackTrackSpec
                {
                    Urls = new List<string>(fallbackAacAudio.Urls),
                    Headers = new Dictionary<string, string>(mediaHeaders, StringComparer.OrdinalIgnoreCase),
                    MimeType = fallbackAacAudio.MimeType,
                    Codec = fallbackAacAudio.Codecs,
                    Bandwidth = fallbackAacAudio.Bandwidth,
                    DurationMs = durationMs,
                    CacheKey = "",
                    BypassCache = true,
                    StrictOriginHeaders = false
                }
                : null;
#if ABPLAYER_PICO
            if (chosen.IsHdr || orderedTiers.Any(t => t.IsHdr))
            {
                Debug.Log($"[BiliVideo] pref={preferredQuality} selected={chosen.TierKey}(qn={chosen.Qn},codec={chosen.Codecs},{chosen.Width}x{chosen.Height}@{chosen.Fps:0.#}) tiers={string.Join(",", orderedTiers.Select(t => $"{t.TierKey}:{t.Qn}"))}");
            }
            if (bestAudio != null && BilibiliMediaUrlRules.IsSurroundOrHiResAudio(bestAudio.Codecs, bestAudio.MimeType))
            {
                Debug.Log($"[BiliAudio] selected codec={bestAudio.Codecs} mime={bestAudio.MimeType} bw={bestAudio.Bandwidth} fallbackAac={(fallbackAacAudio != null)}");
            }
#endif
            return true;
        }

        bool TryPopulateDurlDescriptor(JObject data, PlaybackSourceDescriptor descriptor)
        {
            var durlArr = data["durl"] as JArray;
            if (durlArr == null || durlArr.Count == 0) return false;

            var mediaHeaders = CreateMediaHeaders();
            descriptor.DurlSegments.Clear();
            descriptor.VideoTrack = null;
            descriptor.AudioTrack = null;

            long totalMs = 0;
            foreach (var seg in durlArr.OfType<JObject>())
            {
                var urls = CollectMediaUrls(seg);
                if (urls.Count == 0) continue;
                long segLenMs = (long?)seg["length"] ?? 0L;
                long segSize = (long?)seg["size"] ?? 0L;
                totalMs += Math.Max(0L, segLenMs);
                descriptor.DurlSegments.Add(new PlaybackDurlSegment
                {
                    Urls = urls,
                    Headers = new Dictionary<string, string>(mediaHeaders, StringComparer.OrdinalIgnoreCase),
                    DurationMs = segLenMs,
                    SizeBytes = segSize,
                    BypassCache = true,
                    StrictOriginHeaders = false
                });
            }

            if (descriptor.DurlSegments.Count == 0) return false;
            if (totalMs > 0) descriptor.DurationSeconds = totalMs / 1000d;

            int qn = (int?)data["quality"] ?? 64;
            ClassifyQualityTier(qn, 0, qn >= 80 ? 1080 : qn >= 64 ? 720 : qn >= 32 ? 480 : 360, 30f,
                out string key, out string label, out _);
            descriptor.ActiveQuality = key;
            descriptor.MimeType = DetectDurlMimeType(descriptor.DurlSegments[0].Urls[0]);
            descriptor.Qualities.Clear();
            descriptor.Qualities.Add(new PlaybackQualityOption
            {
                Key = key,
                Label = label,
                Qn = qn,
                Height = qn >= 80 ? 1080 : qn >= 64 ? 720 : qn >= 32 ? 480 : 360,
                Fps = 30f,
                Available = true
            });
            return true;
        }

        static string DetectDurlMimeType(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return "";
            if (Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            {
                string path = uri.AbsolutePath ?? "";
                if (path.EndsWith(".flv", StringComparison.OrdinalIgnoreCase))
                    return "video/x-flv";
                if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase))
                    return "video/mp4";
            }
            return "";
        }

        // ---------------------------------------------------------------------
        // On-Device Bilibili Official & AI Subtitles
        // ---------------------------------------------------------------------

        public IEnumerator FetchPlayerSubtitles(string bvid, long aid, long cid, Action<List<PlaybackSubtitleOption>> done,
            Action<string> musicTitle = null)
        {
            var results = new List<PlaybackSubtitleOption>();
            if (cid <= 0 || (string.IsNullOrWhiteSpace(bvid) && aid <= 0))
            {
                done?.Invoke(results);
                yield break;
            }

            var qParams = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["cid"] = cid.ToString(CultureInfo.InvariantCulture)
            };
            if (!string.IsNullOrWhiteSpace(bvid))
                qParams["bvid"] = bvid.Trim();
            if (aid > 0)
                qParams["aid"] = aid.ToString(CultureInfo.InvariantCulture);

            JObject json = null;
            yield return GetWbiJson("/x/player/wbi/v2", "/x/player/v2", qParams, (j, _) => json = j, timeoutSec: 8);

            if (musicTitle != null && json?["data"]?["bgm_info"] is JObject bgm)
                musicTitle(LoungeRules.RecognizedSongTitle((string)bgm["music_title"]));
            var subtitles = json?["data"]?["subtitle"]?["subtitles"] as JArray;
            if (subtitles != null)
            {
                foreach (var sub in subtitles.OfType<JObject>())
                {
                    string subUrl = NormalizeImageUrl((string)sub["subtitle_url"]);
                    if (string.IsNullOrWhiteSpace(subUrl)) continue;
                    string lan = ((string)sub["lan"] ?? "").Trim();
                    string lanDoc = ((string)sub["lan_doc"] ?? lan).Trim();
                    string id = ((string)sub["id_str"] ?? (string)sub["id"] ?? "").Trim();
                    int aiType = (int?)sub["ai_type"] ?? 0;
                    bool isAi = aiType > 0 || lan.StartsWith("ai-", StringComparison.OrdinalIgnoreCase);
                    results.Add(new PlaybackSubtitleOption
                    {
                        Id = id,
                        Language = lan,
                        Label = string.IsNullOrEmpty(lanDoc) ? (isAi ? "AI 字幕" : "字幕") : lanDoc,
                        Url = subUrl,
                        IsAi = isAi
                    });
                }
            }

            done?.Invoke(results);
        }

        public IEnumerator DownloadBilibiliSubtitleTrack(PlaybackSubtitleOption option, Action<SubtitleTrack, string> done)
        {
            if (option == null || string.IsNullOrWhiteSpace(option.Url))
            {
                done?.Invoke(null, "字幕地址无效");
                yield break;
            }

            string url = NormalizeImageUrl(option.Url);
            if (!IsAllowedSubtitleUrl(url))
            {
                done?.Invoke(null, "B站字幕地址不符合安全策略");
                yield break;
            }

            string cookieHeader = BuildCookieHeaderForUrl(url, cookies);
#if ABPLAYER_FIELD_DEBUG
            long startedTs = System.Diagnostics.Stopwatch.GetTimestamp();
            string safeRoute = SafeRouteForDebug(url);
#endif

            long code = 0;
            string raw = null;
            JObject json = null;
            bool ok = false;
            string errMsg = "";
#if UNITY_ANDROID && !UNITY_EDITOR
            JObject wrapper = null;
            yield return RunAndroidBridgeHttpRequest(
                "GET", url, cookieHeader, "", "", binaryResponse: false, timeoutSec: 10, trackInteractiveAuth: false, w => wrapper = w);
            code = (long?)wrapper?["statusCode"] ?? 0;
            bool wrapperOk = (bool?)wrapper?["ok"] == true;
            raw = (string)wrapper?["body"] ?? "";
            if (wrapperOk && code >= 200 && code < 300 && !string.IsNullOrWhiteSpace(raw))
            {
                try { json = JObject.Parse(raw); }
                catch (JsonException) { }
            }
            ok = wrapperOk && code >= 200 && code < 300 && json != null;
            errMsg = ok ? "" : ((string)wrapper?["error"] ?? "parse_failed");
#else
            using var req = UnityWebRequest.Get(url);
            req.timeout = 10;
            req.redirectLimit = 0;
            req.SetRequestHeader("User-Agent", DefaultUserAgent);
            req.SetRequestHeader("Referer", DefaultReferer);
            if (!string.IsNullOrEmpty(cookieHeader))
                req.SetRequestHeader("Cookie", cookieHeader);

            yield return req.SendWebRequest();

            code = req.responseCode;
            raw = req.downloadHandler?.text;
            if (req.result == UnityWebRequest.Result.Success && !string.IsNullOrWhiteSpace(raw))
            {
                try { json = JObject.Parse(raw); }
                catch (JsonException) { }
            }
            ok = req.result == UnityWebRequest.Result.Success && json != null;
            errMsg = ok ? "" : (req.error ?? "parse_failed");
#endif
#if ABPLAYER_FIELD_DEBUG
            long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - startedTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            FieldDebug.FieldDebugRecorder.RecordHttp("bilibili", "GET", safeRoute, code, ms, ok, errMsg);
#endif
            if (!ok)
            {
                done?.Invoke(null, code == 0 ? "B站字幕下载失败，请检查网络" : $"B站字幕下载失败 (HTTP {code})");
                yield break;
            }

            var body = json["body"] as JArray;
            if (body == null || body.Count == 0)
            {
                done?.Invoke(null, "B站字幕内容为空");
                yield break;
            }

            // Leave track.Id empty (PC Spatial translation ID) so local Bilibili tracks never hit PC translation endpoints.
            var track = new SubtitleTrack
            {
                Id = "",
                SourceId = option.Id ?? "",
                Kind = option.IsAi ? "platform_asr" : "platform",
                Language = option.Language ?? "",
                JsonUrl = url
            };

            for (int i = 0; i < body.Count; i++)
            {
                if (body[i] is not JObject row) continue;
                double fromSec = (double?)row["from"] ?? 0d;
                double toSec = (double?)row["to"] ?? 0d;
                string content = ((string)row["content"] ?? "").Trim();
                if (string.IsNullOrEmpty(content)) continue;
                long startMs = (long)Math.Round(Math.Max(0d, fromSec) * 1000d);
                long endMs = (long)Math.Round(Math.Max(0d, toSec) * 1000d);
                if (endMs <= startMs) continue;
                track.Cues.Add(new SubtitleCue
                {
                    Id = (i + 1).ToString(CultureInfo.InvariantCulture),
                    StartMs = startMs,
                    EndMs = endMs,
                    Text = content,
                    Translation = ""
                });
            }

            if (track.Cues.Count == 0)
            {
                done?.Invoke(null, "B站字幕内容为空");
                yield break;
            }

            track.RebuildIndex();
            done?.Invoke(track, null);
        }

        // ---------------------------------------------------------------------
        // Codec & Quality Selection Helpers
        // ---------------------------------------------------------------------

        sealed class AudioCandidate
        {
            public List<string> Urls;
            public string MimeType;
            public string Codecs;
            public long Bandwidth;
            public int Channels;
            public int Preference;
        }

        static void AppendDashAudioTokens(JToken token, string defaultCodec, List<(JObject obj, string fallbackCodec)> dst)
        {
            if (token is JArray arr)
            {
                foreach (var item in arr.OfType<JObject>())
                    dst.Add((item, defaultCodec));
            }
            else if (token is JObject single)
            {
                dst.Add((single, defaultCodec));
            }
        }

        AudioCandidate PickBestStereoAacAudio(JArray audioArr)
        {
            if (audioArr == null) return null;
            var list = new List<(JObject obj, string fallbackCodec)>();
            AppendDashAudioTokens(audioArr, "", list);
            return PickBestAudioFromList(list, allowSurroundHiRes: false);
        }

        AudioCandidate PickBestDashAudio(JObject dash, out AudioCandidate fallbackAac)
        {
            fallbackAac = null;
            if (dash == null) return null;

            var standardList = new List<(JObject obj, string fallbackCodec)>();
            AppendDashAudioTokens(dash["audio"], "", standardList);
            var bestStandard = PickBestAudioFromList(standardList, allowSurroundHiRes: false);

#if ABPLAYER_PICO
            var allList = new List<(JObject obj, string fallbackCodec)>(standardList.Count + 4);
            allList.AddRange(standardList);
            if (dash["dolby"] is JObject dolbyObj)
                AppendDashAudioTokens(dolbyObj["audio"], "ec-3", allList);
            if (dash["flac"] is JObject flacObj)
                AppendDashAudioTokens(flacObj["audio"], "fLaC", allList);

            var best = PickBestAudioFromList(allList, allowSurroundHiRes: true);
            if (best != null && (BilibiliMediaUrlRules.IsSurroundOrHiResAudio(best.Codecs, best.MimeType) || best.Channels > 2))
            {
                if (bestStandard != null && (bestStandard.Urls == null || best.Urls == null ||
                    bestStandard.Urls.Count == 0 || best.Urls.Count == 0 ||
                    !string.Equals(bestStandard.Urls[0], best.Urls[0], StringComparison.Ordinal)))
                {
                    fallbackAac = bestStandard;
                }
            }
            return best ?? bestStandard;
#else
            return bestStandard;
#endif
        }

        AudioCandidate PickBestAudioFromList(List<(JObject obj, string fallbackCodec)> entries, bool allowSurroundHiRes)
        {
            AudioCandidate best = null;
            for (int i = 0; i < entries.Count; i++)
            {
                var aObj = entries[i].obj;
                var urls = CollectMediaUrls(aObj);
                if (urls.Count == 0) continue;
                string codecs = ((string)aObj["codecs"] ?? "").Trim();
                if (codecs.Length == 0 && !string.IsNullOrEmpty(entries[i].fallbackCodec))
                    codecs = entries[i].fallbackCodec;
                string mime = ((string)aObj["mimeType"] ?? (string)aObj["mime_type"] ?? "audio/mp4").Trim();
                long bw = (long?)aObj["bandwidth"] ?? 0L;
                var count = aObj["channelCount"] ?? aObj["channel_count"] ?? aObj["channels"];
                int.TryParse(count?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int channels);
                int preference = BilibiliMediaUrlRules.RankDashAudioCandidate(codecs, mime, channels, allowSurroundHiRes);
                if (preference < 0) continue;

                var cand = new AudioCandidate
                {
                    Urls = urls,
                    MimeType = string.IsNullOrEmpty(mime) ? "audio/mp4" : mime,
                    Codecs = codecs,
                    Bandwidth = bw,
                    Channels = channels,
                    Preference = preference
                };
                if (best == null ||
                    cand.Preference > best.Preference ||
                    (cand.Preference == best.Preference && cand.Bandwidth > best.Bandwidth))
                {
                    best = cand;
                }
            }
            return best;
        }

        static bool IsPcdnMediaUrl(string url) => BilibiliMediaUrlRules.IsPcdnMediaUrl(url);

        List<string> CollectMediaUrls(JObject obj)
        {
            var raw = new List<string>();
            void Add(string u)
            {
                if (!string.IsNullOrWhiteSpace(u)) raw.Add(u);
            }
            Add((string)obj["baseUrl"]);
            Add((string)obj["base_url"]);
            Add((string)obj["url"]);
            foreach (string key in new[] { "backupUrl", "backup_url" })
            {
                if (obj[key] is JArray arr)
                {
                    foreach (var item in arr) Add((string)item);
                }
            }
            return BilibiliMediaUrlRules.FilterAndOrderMediaUrls(raw, ResolvePreviewOrigin());
        }

        public static float ParseFrameRate(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0f;
            if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
                return Math.Max(0f, token.Value<float>());
            string s = token.ToString().Trim();
            if (s.Length == 0) return 0f;
            int slash = s.IndexOf('/');
            if (slash > 0)
            {
                if (double.TryParse(s.Substring(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                    double.TryParse(s.Substring(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                    den > 0d)
                {
                    return (float)(num / den);
                }
                return 0f;
            }
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && v > 0f ? v : 0f;
        }

#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        static bool HasHardwareDecoder(int id, string codec, int width, int height, float fps, bool hdr)
        {
            if (width <= 0 || height <= 0) return !hdr;
            var prefix = codec.ToLowerInvariant();
            string mime = id == 13 || prefix.StartsWith("av01") ? "video/av01" :
                id == 12 || prefix.StartsWith("hev") || prefix.StartsWith("hvc") ? "video/hevc" :
                id == 7 || prefix.StartsWith("avc") ? "video/avc" : null;
            if (mime == null) return !hdr;
            try
            {
                using var probe = new UnityEngine.AndroidJavaClass("com.abplayer.xr.DecodeCapabilities");
                return probe.CallStatic<bool>("supports", mime, width, height, fps, hdr);
            }
            catch (UnityEngine.AndroidJavaException e)
            {
                UnityEngine.Debug.LogWarning("[ABPlayer] MediaCodec probe unavailable: " + e.Message);
                return !hdr;
            }
        }
#endif
        static bool IsQuestDecodableVideoCodec(int codecId, string codecs)
        {
            string c = (codecs ?? "").ToLowerInvariant();
            // Reject Dolby Vision codecs (Profile 5/8) even when tagged codecId == 12 (HEVC) to avoid purple/green output on Quest 3.
            if (c.StartsWith("dvh1", StringComparison.Ordinal) ||
                c.StartsWith("dvhe", StringComparison.Ordinal) ||
                c.StartsWith("dav1", StringComparison.Ordinal))
                return false;
            if (c.StartsWith("avc", StringComparison.Ordinal) || codecId == 7) return true;
            if (c.StartsWith("hev", StringComparison.Ordinal) || c.StartsWith("hvc", StringComparison.Ordinal) || codecId == 12) return true;
            if (c.StartsWith("av01", StringComparison.Ordinal) || codecId == 13) return true;
            return codecId == 0 && string.IsNullOrEmpty(c);
        }

        static int VideoCodecPreference(int codecId, string codecs, int qn)
        {
            string c = (codecs ?? "").ToLowerInvariant();
            bool isAvc = c.StartsWith("avc", StringComparison.Ordinal) || codecId == 7;
            bool isHevc = c.StartsWith("hev", StringComparison.Ordinal) || c.StartsWith("hvc", StringComparison.Ordinal) || codecId == 12;
            bool isAv1 = c.StartsWith("av01", StringComparison.Ordinal) || codecId == 13;
#if ABPLAYER_PICO
            return isAv1 ? 3 : isHevc ? 2 : isAvc ? 1 : 0;
#else
            // Quest 3 MediaCodec decodes HEVC/AVC/AV1 in hardware; prefer HEVC for 4K+, AVC >= HEVC > AV1 for <=1080p.
            if (qn >= 120)
                return isHevc ? 3 : isAvc ? 2 : isAv1 ? 1 : 0;
            return isAvc ? 3 : isHevc ? 2 : isAv1 ? 1 : 0;
#endif
        }

        // Keep widescreen encodes such as 3840x1600 and rotated video in their
        // native tier. A quality ID alone is only useful when dimensions are absent.
        static int ResolutionEdge(int width, int height)
        {
            if (width <= 0 || height <= 0) return 0;
            int longEdge = Math.Max(width, height);
            int cropped = longEdge >= 7680 ? 4320 : longEdge >= 3840 ? 2160 :
                          longEdge >= 2560 ? 1440 : longEdge >= 1920 ? 1080 :
                          longEdge >= 1280 ? 720 : longEdge >= 848 ? 480 : 0;
            int shortEdge = Math.Min(width, height);
            return longEdge <= shortEdge * 2.5f ? Math.Max(shortEdge, cropped) : shortEdge;
        }

        internal static bool BelowRequestedResolution(string preference, int width, int height)
        {
            string p = (preference ?? "").Trim().ToLowerInvariant();
            if (p.EndsWith("_hdr", StringComparison.Ordinal))
                p = p.Substring(0, p.Length - 4);
            int edge = ResolutionEdge(width, height);
            int min = p switch
            {
                "8k" => 4000, "4k" => 2000, "2k" => 1400,
                "1080p60" or "1080p" => 1000, "720p60" or "720p" => 700,
                "480p" => 450, _ => 0
            };
            return edge > 0 && edge < min;
        }

        public static void ClassifyQualityTier(int qn, int width, int height, float fps, out string key, out string label, out int rank)
        {
            bool highFps = fps >= 48f;
            int shortEdge = width > 0 && height > 0 ? ResolutionEdge(width, height) : Math.Max(width, height);
            if (width > 0 && height > 0 && ((qn == 127 && shortEdge < 4000) ||
                (qn is 120 or 126 && shortEdge < 2000) ||
                (qn is 116 or 112 or 100 or 80 && shortEdge < 1000) ||
                (qn is 74 or 64 && shortEdge < 700) || (qn == 32 && shortEdge < 450)))
                qn = 0;

#if ABPLAYER_PICO
            if (qn == 125 || qn == 129)
            {
                // PICO Space Pro supports native 10-bit PQ/HLG HDR output. Give HDR tracks
                // a distinct tier key per actual resolution/rate so they never collide with SDR.
                if (shortEdge > 0)
                {
                    ClassifyQualityTier(0, width, height, fps, out key, out label, out rank);
                    key += "_hdr";
                    label += " HDR";
                    rank += 15;
                }
                else
                {
                    key = "4k_hdr";
                    label = "HDR";
                    rank = 815;
                }
                return;
            }
#endif
            if (qn == 127 || shortEdge >= 4000)
            {
                key = "8k"; label = "8K"; rank = 900; return;
            }
            if (qn == 125 || qn == 129)
            {
                if (shortEdge > 0 && shortEdge < 2000)
                {
                    if (shortEdge >= 1000)
                    {
                        key = highFps ? "1080p60" : "1080p";
                        label = highFps ? "1080P60 HDR" : "1080P HDR";
                        rank = highFps ? 700 : 600;
                        return;
                    }
                    key = "720p"; label = "720P HDR"; rank = 400; return;
                }
                key = "4k"; label = "4K HDR"; rank = 800; return;
            }
            if (qn == 120 || qn == 126 || shortEdge >= 2000)
            {
                key = "4k"; label = highFps ? "4K 60" : "4K"; rank = highFps ? 810 : 800; return;
            }
#if ABPLAYER_PICO
            if (shortEdge >= 1400)
            {
                key = "2k"; label = highFps ? "2K 60" : "2K"; rank = highFps ? 750 : 740; return;
            }
#endif
            if (qn == 116 || (shortEdge >= 1000 && highFps))
            {
                key = "1080p60"; label = "1080P60"; rank = 700; return;
            }
            if (qn == 112 || qn == 100 || qn == 80 || shortEdge >= 1000)
            {
                key = "1080p"; label = qn == 112 ? "1080P 高码" : qn == 100 ? "1080P 智能修复" : "1080P"; rank = 600; return;
            }
            if (qn == 74 || (shortEdge >= 700 && highFps))
            {
                key = "720p60"; label = "720P60"; rank = 500; return;
            }
            if (qn == 64 || shortEdge >= 700)
            {
                key = "720p"; label = "720P"; rank = 400; return;
            }
            if (qn == 32 || shortEdge >= 450)
            {
                key = "480p"; label = "480P"; rank = 300; return;
            }
            key = "360p"; label = "360P"; rank = 200;
        }

        static bool IsBetterWithinTier(DashCandidate candidate, DashCandidate current)
        {
#if ABPLAYER_PICO
            if (candidate.IsHdr && current.IsHdr)
            {
                if (candidate.Fps != current.Fps) return candidate.Fps > current.Fps;
                // Prefer standard PQ/HLG HDR (qn=125) over HDR Vivid (qn=129) at equal fps.
                if (candidate.Qn != current.Qn) return candidate.Qn == 125;
                if (candidate.CodecPref != current.CodecPref) return candidate.CodecPref > current.CodecPref;
                return candidate.Bandwidth > current.Bandwidth;
            }
#endif
            // Prefer SDR over HDR/DV inside the same tier (e.g. qn=120 over qn=125/129),
            // then higher Qn (e.g. 1080P+ qn=112 over 1080P qn=80), then codec pref, then bandwidth.
            bool candSdr = candidate.Qn != 125 && candidate.Qn != 126 && candidate.Qn != 129;
            bool curSdr = current.Qn != 125 && current.Qn != 126 && current.Qn != 129;
            if (candSdr != curSdr) return candSdr;
            if (candidate.Qn != current.Qn) return candidate.Qn > current.Qn;
#if ABPLAYER_PICO
            if (candidate.Fps != current.Fps) return candidate.Fps > current.Fps;
#endif
            if (candidate.CodecPref != current.CodecPref) return candidate.CodecPref > current.CodecPref;
            return candidate.Bandwidth > current.Bandwidth;
        }

        static DashCandidate SelectPreferredTier(List<DashCandidate> orderedHighToLow, string preferredQuality)
        {
            string pref = (preferredQuality ?? "").Trim().ToLowerInvariant();
#if ABPLAYER_PICO
            bool forceSdr = MyVulkanSurfacePlugin.Instance != null &&
                            MyVulkanSurfacePlugin.Instance.HdrPreference == HdrOutputPreference.ForceSdr;
#endif
            if (pref.Length == 0 || pref == "auto")
            {
#if !ABPLAYER_PICO
                // Cap default auto selection at <= 4K SDR (rank <= 810, !IsHdr) so Quest 3 avoids accidental 8K decode stutter
                // or un-tonemapped PQ HDR tinting when SDR alternatives exist.
                for (int i = 0; i < orderedHighToLow.Count; i++)
                {
                    if (!orderedHighToLow[i].IsHdr && orderedHighToLow[i].TierRank <= 810)
                        return orderedHighToLow[i];
                }
                for (int i = 0; i < orderedHighToLow.Count; i++)
                {
                    if (orderedHighToLow[i].TierRank <= 810)
                        return orderedHighToLow[i];
                }
#else
                if (forceSdr)
                {
                    for (int i = 0; i < orderedHighToLow.Count; i++)
                    {
                        if (!orderedHighToLow[i].IsHdr)
                            return orderedHighToLow[i];
                    }
                }
#endif
                return orderedHighToLow[0];
            }

            // 1. Exact tier key or numeric qn match
            for (int i = 0; i < orderedHighToLow.Count; i++)
            {
                var c = orderedHighToLow[i];
                if (string.Equals(c.TierKey, pref, StringComparison.OrdinalIgnoreCase) ||
                    c.Qn.ToString(CultureInfo.InvariantCulture) == pref)
                    return c;
            }

            // 2. Cap-based graceful match (e.g. "2k" -> highest <= 1440p; "4k" when guest -> highest available)
            int desiredRank = pref switch
            {
#if ABPLAYER_PICO
                "8k_hdr" => 915,
                "8k" or "4320p" => forceSdr ? 900 : 915,
                "4k_hdr" => 825,
                "4k" or "2160p" => forceSdr ? 810 : 825,
                "2k_hdr" => 765,
                "2k" or "1440p" => forceSdr ? 750 : 765,
                "1080p60_hdr" => 715,
                "1080p60" => forceSdr ? 700 : 715,
                "1080p_hdr" => 615,
                "1080p" or "1080p+" => forceSdr ? 600 : 615,
                "720p60_hdr" => 515,
                "720p60" => forceSdr ? 500 : 515,
                "720p_hdr" => 415,
                "720p" => forceSdr ? 400 : 415,
#else
                "8k" => 900,
                "4k" or "2160p" => 810,
                "2k" or "1440p" => 750,
                "1080p60" => 700,
                "1080p" or "1080p+" => 600,
                "720p60" => 500,
                "720p" => 400,
#endif
                "480p" => 300,
                "360p" => 200,
                _ => 810
            };

            for (int i = 0; i < orderedHighToLow.Count; i++)
            {
                if (orderedHighToLow[i].TierRank <= desiredRank)
                    return orderedHighToLow[i];
            }
            return orderedHighToLow[orderedHighToLow.Count - 1];
        }
    }
}
