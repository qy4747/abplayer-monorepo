using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    public sealed partial class BilibiliClient
    {
        // ---------------------------------------------------------------------
        // Catalog Browse (recommend / short / popular / partition / search /
        // dynamic / history / toview / favorite)
        // ---------------------------------------------------------------------

        // Keep the existing 番剧 picker id. PGC season types and archive region ids are separate namespaces.
        internal static readonly (string id, string label, int seasonType)[] PgcPartitions =
        {
            ("13", "番剧", 1), ("movie", "电影", 2), ("tv", "电视剧", 5),
            ("documentary", "纪录片", 3), ("guochuang", "国创", 4), ("variety", "综艺", 7)
        };

        public IEnumerator Browse(CatalogBrowseState state, string cursor, Action<CatalogPage> done)
        {
            int version = state.Version;
            var page = new CatalogPage();
            string cat = (state.Tab ?? "recommend").Trim().ToLowerInvariant();
            string q = (state.Search ?? "").Trim();
            string rawCursor = (cursor ?? "").Trim();
            int pageNum = int.TryParse(rawCursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pn) && pn > 0 ? pn : 1;

            yield return EnsureVisitorCookies();
            if (state.Version != version) yield break;

            // 1. Direct BV / av / ep / ss / bilibili.com / b23.tv link resolution
            if (cat == "live" && !IsDirectVideoInput(q))
            {
                long roomId = LiveRoomId(q, allowNumber: true);
                if (roomId > 0) yield return BrowseLiveRoom(roomId, page);
                else yield return BrowseLive(state, q, rawCursor, page);
                done?.Invoke(page);
                yield break;
            }
            if (!string.IsNullOrEmpty(q) && IsDirectVideoInput(q))
            {
                yield return BrowseDirectVideo(q, page);
                done?.Invoke(page);
                yield break;
            }

            int seasonType = cat == "partition" ? PgcPartitions.FirstOrDefault(p => p.id == state.Partition).seasonType : 0;
            // 2. Keyword search within account favorites, a PGC category, shorts, or the whole site.
            if (!string.IsNullOrEmpty(q))
            {
                if (cat == "favorite")
                    yield return BrowseAccountFavorites(state.FavFolderId, pageNum, page, q);
                else
                    yield return BrowseSearch(q, cat, seasonType, pageNum, page);
                done?.Invoke(page);
                yield break;
            }

            // 3. Category feeds
            switch (cat)
            {
                case "popular":
                    yield return BrowsePopular(pageNum, page);
                    break;
                case "partition" when seasonType > 0:
                    yield return BrowseSeasonIndex(seasonType, pageNum, page);
                    break;
                case "partition":
                    int ridNum = int.TryParse(state.Partition, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) && r > 0 ? r : 129;
                    yield return BrowsePartition(ridNum, pageNum, page);
                    break;
                case "short":
                    yield return BrowseShort(state, pageNum, page);
                    break;
                case "dynamic":
                    yield return BrowseDynamic(rawCursor, page);
                    break;
                case "history":
                    yield return BrowseHistory(rawCursor, page);
                    break;
                case "toview":
                    yield return BrowseWatchLater(pageNum, page);
                    break;
                case "favorite":
                    yield return BrowseAccountFavorites(state.FavFolderId, pageNum, page);
                    break;
                case "uploader":
                    yield return BrowseUploaderVideos(state, pageNum, page);
                    break;
                default:
                    yield return BrowseRecommend(pageNum, page);
                    break;
            }

            done?.Invoke(page);
        }

        IEnumerator BrowseDirectVideo(string rawInput, CatalogPage page)
        {
            string resolvedUri = rawInput;
            if (NeedsShortUrlResolution(rawInput))
                yield return ResolveShortUrl(ExtractUrlOrSelf(rawInput), u => resolvedUri = u);

            long roomId = LiveRoomId(resolvedUri);
            if (roomId > 0)
            {
                yield return BrowseLiveRoom(roomId, page);
                yield break;
            }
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
                    ViewInfo pgcInfo = null;
                    string pgcErr = null;
                    yield return FetchPgcSeasonInfo(info.RedirectEpId, 0L, (v, e) => { pgcInfo = v; pgcErr = e; });
                    if (pgcInfo != null) info = pgcInfo;
                    else if (!string.IsNullOrEmpty(pgcErr)) error = pgcErr;
                }
            }

            if (info == null)
            {
                page.Message = string.IsNullOrEmpty(error) ? "无法解析该 B站视频链接" : error;
                yield break;
            }

            if (info.IsPgc)
            {
                long targetEp = info.ActiveEpId > 0 ? info.ActiveEpId : (info.Parts.Count > 0 ? info.Parts[0].EpisodeId : 0L);
                string pgcUri = targetEp > 0
                    ? $"https://www.bilibili.com/bangumi/play/ep{targetEp}"
                    : $"https://www.bilibili.com/bangumi/play/ss{info.SeasonId}";
                page.Items.Add(BuildCatalogMedia(
                    targetEp > 0 ? "ep" + targetEp : "ss" + info.SeasonId,
                    pgcUri, info.Title, info.Author,
                    info.CoverUrl, info.AvatarUrl, info.DurationSeconds, info.Description, 0L, info.Stats?.Clone()));
                page.Next = "";
                yield break;
            }

            int pNum = ExtractPageNumber(resolvedUri);
            if (pNum <= 1) pNum = ExtractPageNumber(rawInput);
            string canonical = $"https://www.bilibili.com/video/{info.Bvid}" + (pNum > 1 ? $"?p={pNum}" : "");
            page.Items.Add(BuildCatalogMedia(
                info.Bvid, canonical, info.Title, info.Author,
                info.CoverUrl, info.AvatarUrl, info.DurationSeconds, info.Description, info.AuthorMid, info.Stats?.Clone()));
            page.Next = "";
        }

        public IEnumerator FetchSearchSuggestions(string rawQuery, Action<List<string>> done, int maxCount = BilibiliSearchSuggestRules.DefaultMaxCount)
        {
            string q = (rawQuery ?? "").Trim();
            if (!BilibiliSearchSuggestRules.ShouldFetchLive(q, IsDirectVideoInput(q)) || maxCount <= 0)
            {
                done?.Invoke(new List<string>());
                yield break;
            }

            float now = Time.unscaledTime;
            if (suggestCache.TryGetValue(q, out var cached) && now - cached.fetchedAt <= SuggestCacheTtlSeconds)
            {
                done?.Invoke(cached.items.Take(maxCount).ToList());
                yield break;
            }

            string url = $"{SuggestOrigin}/main/suggest?term={Uri.EscapeDataString(q)}&main_ver=v1";
            JObject json = null;
            yield return SendJsonGet(url, (j, _, __, ___) => json = j, timeoutSec: 4);

            var suggestions = new List<string>();
            if (json != null && ((int?)json["code"] ?? -1) == 0 &&
                json["result"] is JObject resultObj && resultObj["tag"] is JArray tags)
            {
                var raw = new List<string>(tags.Count);
                foreach (var tag in tags.OfType<JObject>())
                {
                    string term = (string)tag["value"] ?? (string)tag["term"] ?? (string)tag["name"] ?? "";
                    if (!string.IsNullOrWhiteSpace(term)) raw.Add(term);
                }
                suggestions = BilibiliSearchSuggestRules.NormalizeSuggestions(raw, q, Math.Max(maxCount, BilibiliSearchSuggestRules.DefaultMaxCount));
                if (suggestCache.Count >= 64) suggestCache.Clear();
                suggestCache[q] = (Time.unscaledTime, suggestions);
            }
            done?.Invoke(suggestions.Take(maxCount).ToList());
        }

        static void AddSeasons(JArray rows, int seasonType, CatalogPage page)
        {
            foreach (var row in rows.OfType<JObject>())
            {
                if (!TryReadLong(row["season_id"], out long id) || id <= 0) continue;
                int type = TryReadInt(row["season_type"], out int parsed) ? parsed : seasonType;
                if (seasonType > 0 && type != seasonType) continue;
                string key = "ss" + id.ToString(CultureInfo.InvariantCulture);
                string label = PgcPartitions.FirstOrDefault(p => p.seasonType == type).label
                    ?? TryReadString(row["season_type_name"], "影视");
                string badge = TryReadString(row["badge"]);
                if (badge.Length == 0 && row["badges"] is JArray badges && badges.First is JObject first)
                    badge = TryReadString(first["text"]);
                string status = TryReadString(row["index_show"]);
                if (badge.Length > 0) label += " · " + badge;
                if (status.Length > 0) label += " · " + status;
                string orderText = TryReadString(row["order"]).Trim();
                string scoreText = TryReadString(row["score"]).Trim();
                if (scoreText.Length == 0 && row["media_score"] is JObject mediaScore)
                    scoreText = TryReadString(mediaScore["score"]).Trim();
                var pgcStats = new BilibiliMediaStats
                {
                    IsPgc = true,
                    ViewsText = orderText,
                    ScoreText = scoreText
                };
                page.Items.Add(BuildCatalogMedia(key, "https://www.bilibili.com/bangumi/play/" + key,
                    StripHtmlTags(TryReadString(row["title"])), label, TryReadString(row["cover"]), "", 0, "", 0L,
                    pgcStats.HasAny ? pgcStats : null));
            }
        }

        IEnumerator BrowseSeasonIndex(int seasonType, int pageNum, CatalogPage page)
        {
            string url = $"{ApiOrigin}/pgc/season/index/result?season_type={seasonType}&type=1&order=2&sort=0&page={pageNum}&pagesize=16";
            JObject json = null;
            long httpCode = 0;
            yield return SendJsonGet(url, (j, c, _, __) => { json = j; httpCode = c; });
            var data = json?["data"] as JObject;
            if (TryReadInt(json?["code"], out int code) && code == 0 && data?["list"] is JArray rows)
            {
                AddSeasons(rows, seasonType, page);
                if (page.Items.Count > 0)
                {
                    if (CatalogMedia.Flag(data["has_next"])) page.Next = (pageNum + 1).ToString(CultureInfo.InvariantCulture);
                    yield break;
                }
                if (pageNum > 1 && rows.Count == 0 && !CatalogMedia.Flag(data["has_next"])) yield break;
            }
            page.Message = FormatNetworkError(httpCode, "无法获取 B站片单，点此重试");
        }

        IEnumerator BrowseSearch(string keyword, string category, int seasonType, int pageNum, CatalogPage page)
        {
            var qParams = new Dictionary<string, string>
            {
                ["keyword"] = keyword,
                ["page"] = pageNum.ToString(CultureInfo.InvariantCulture),
                ["page_size"] = (category == "short" ? 24 : 20).ToString(CultureInfo.InvariantCulture)
            };
            if (category == "short") qParams["duration"] = "1";

            JObject data = null;
            JArray rows = null;
            long httpCode = 0;
            void Receive(JObject json, long status)
            {
                httpCode = status;
                data = TryReadInt(json?["code"], out int code) && code == 0 ? json["data"] as JObject : null;
            }

            // Combined search returns separate media groups without BV ids, repeated on subsequent pages.
            if (category != "short" && seasonType == 0)
            {
                yield return GetWbiJson("/x/web-interface/wbi/search/all/v2", "/x/web-interface/search/all/v2", qParams, Receive);
                if (data?["result"] is JArray groups)
                {
                    foreach (var group in groups.OfType<JObject>())
                    {
                        if (group["data"] is not JArray items) continue;
                        string kind = TryReadString(group["result_type"]);
                        if (kind == "video") rows = items;
                        else if (pageNum == 1 && kind is "media_bangumi" or "media_ft") AddSeasons(items, 0, page);
                    }
                }
            }
            // Retain video-only search as a fallback when combined search is unavailable.
            if (rows == null && page.Items.Count == 0)
            {
                qParams["search_type"] = seasonType switch
                {
                    0 => "video",
                    1 or 4 => "media_bangumi",
                    _ => "media_ft"
                };
                yield return GetWbiJson("/x/web-interface/wbi/search/type", "/x/web-interface/search/type", qParams, Receive);
                rows = data?["result"] as JArray;
            }
            if (data == null)
            {
                page.Message = FormatNetworkError(httpCode, "搜索 B站失败，点此重试");
                yield break;
            }
            if (seasonType > 0 && rows != null)
                AddSeasons(rows, seasonType, page);
            else if (rows != null)
            {
                foreach (var row in rows.OfType<JObject>())
                {
                    string bvid = ((string)row["bvid"] ?? "").Trim();
                    if (string.IsNullOrEmpty(bvid)) continue;
                    double dur = ParseDuration(row["duration"]);
                    if (category == "short" && (dur < 10d || dur > 240d)) continue;
                    string title = StripHtmlTags((string)row["title"] ?? bvid);
                    string author = ((string)row["author"] ?? "B站UP主").Trim();
                    long authorMid = TryReadLong(row["mid"], out long parsedSearchMid) ? parsedSearchMid : 0L;
                    string cover = NormalizeImageUrl((string)row["pic"]);
                    string avatar = NormalizeImageUrl((string)row["upic"] ?? (string)row["pic"]);
                    string desc = (string)row["description"] ?? "";
                    long searchPub = TryReadLong(row["pubdate"], out long parsedSearchPub) && parsedSearchPub > 0L ? parsedSearchPub : 0L;
                    long searchDm = ReadStatCount(row["danmaku"]);
                    if (searchDm < 0) searchDm = ReadStatCount(row["video_review"]);
                    var searchStats = new BilibiliMediaStats
                    {
                        Views = ReadStatCount(row["play"]),
                        Danmaku = searchDm,
                        Replies = ReadStatCount(row["review"]),
                        Likes = ReadStatCount(row["like"]),
                        Favorites = ReadStatCount(row["favorites"]),
                        PubDateUtc = searchPub
                    };
                    page.Items.Add(BuildCatalogMedia(
                        bvid, "https://www.bilibili.com/video/" + bvid, title, author, cover, avatar, dur, desc, authorMid,
                        searchStats.HasAny ? searchStats : null));
                }
            }
            int numPages = (int?)data?["numPages"] ?? 0;
            bool hadRawRows = rows != null && rows.Count > 0;
            // The media_* APIs mix several season types. A filtered page can still have more matches.
            bool hasMore = rows != null && (numPages > 0 ? pageNum < numPages : hadRawRows);
            page.Next = hasMore ? (pageNum + 1).ToString(CultureInfo.InvariantCulture) : "";
        }

        internal const int RelatedCount = 6;

        internal IEnumerator RelatedVideos(long aid, Action<CatalogPage> done)
        {
            int auth = AuthVersion;
            JObject json = null;
            yield return SendJsonGet($"{ApiOrigin}/x/web-interface/archive/related?aid={Number(aid)}",
                (result, _, _, _) => json = result);
            done(auth == AuthVersion ? ParseRelatedVideos(aid, json) : new CatalogPage { Message = "账号已切换" });
        }

        CatalogPage ParseRelatedVideos(long aid, JObject json)
        {
            var page = new CatalogPage();
            string error = InteractionError(json, "推荐加载失败");
            if (error != null || json?["data"] is not JArray rows)
            {
                page.Message = error ?? "未收到有效推荐";
                return page;
            }
            var seen = new HashSet<long> { aid };
            foreach (var token in rows)
            {
                if (token is not JObject row || !TryReadLong(row["aid"], out long id) || id <= 0) continue;
                string bv = TryReadString(row["bvid"]).Trim();
                if (bv.Length != 12 || ExtractBvid(bv) != bv || string.IsNullOrWhiteSpace(TryReadString(row["title"])) ||
                    !seen.Add(id)) continue;
                var item = ParseArchiveMedia(row);
                item.Uri = "https://www.bilibili.com/video/" + bv;
                page.Items.Add(item);
                if (page.Items.Count == RelatedCount) break;
            }
            if (page.Items.Count == 0) page.Message = "暂无相关推荐";
            return page;
        }

        IEnumerator BrowseRecommend(int pageNum, CatalogPage page)
        {
            int authSnap = AuthVersion;
            if (LoggedIn && HasAppAccessKey && Time.unscaledTime >= appRecommendPausedUntil)
            {
                yield return BrowseRecommendApp(pageNum, page, authSnap);
                if (AuthVersion != authSnap) yield break;
                if (page.Items.Count > 0)
                {
                    page.Next = (pageNum + 1).ToString(CultureInfo.InvariantCulture);
                    yield break;
                }
                page.Message = "";
            }
            yield return BrowseRecommendWeb(pageNum, page, authSnap);
        }

        IEnumerator BrowseRecommendApp(int pageNum, CatalogPage page, int authSnap)
        {
            string accessKey = GetAppAccessKey();
            if (string.IsNullOrEmpty(accessKey)) yield break;

            var qParams = BilibiliAppFeedRules.BuildAppRecommendParams(pageNum, accessKey);
            string signedQuery = BilibiliAppFeedRules.SignAppParams(
                qParams,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                out _);
            string url = $"{AppOrigin}/x/v2/feed/index?{signedQuery}";
            var headers = BilibiliAppFeedRules.BuildAppRecommendHeaders(
                ResolveAppBuvid(),
                Mid,
                appSessionId,
                GenerateAppTraceId());

            JObject json = null;
            long httpCode = 0;
            yield return SendJsonGet(
                url,
                (j, c, _, __) => { json = j; httpCode = c; },
                timeoutSec: 10,
                refererOverride: "",
                userAgentOverride: BilibiliAppFeedRules.AppUserAgent,
                extraHeaders: headers,
                sendCookies: false);

            if (AuthVersion != authSnap) yield break;

            int apiCode = TryReadInt(json?["code"], out int parsedCode) ? parsedCode : -1;
            var itemsArr = apiCode == 0 ? (json?["data"] as JObject)?["items"] as JArray : null;
            if (itemsArr != null)
            {
                var recentAids = new List<long>(itemsArr.Count);
                foreach (var row in itemsArr.OfType<JObject>())
                {
                    var media = ParseAppRecommendMedia(row, out long aid);
                    if (media == null) continue;
                    page.Items.Add(media);
                    if (aid > 0L) recentAids.Add(aid);
                }
                if (recentAids.Count > 0)
                    BilibiliAppFeedRules.AppendRecentAids(recommendRecentAids, recentAids);
            }

            if (page.Items.Count > 0)
            {
                appRecommendConsecutiveFailures = 0;
                yield break;
            }

            appRecommendConsecutiveFailures++;
            float pauseSec = BilibiliAppFeedRules.ComputeAppFeedBackoffSeconds(httpCode, apiCode, appRecommendConsecutiveFailures);
            if (pauseSec > 0f)
                appRecommendPausedUntil = Time.unscaledTime + pauseSec;
            Debug.LogWarning($"[BiliFeed] app_rcmd_fallback http={httpCode} code={apiCode} pauseSec={pauseSec:F0}");
        }

        CatalogMedia ParseAppRecommendMedia(JObject row, out long aid)
        {
            aid = 0L;
            if (row == null) return null;
            string cardGoto = TryReadString(row["card_goto"]).Trim();
            string gotoKind = TryReadString(row["goto"]).Trim();
            bool hasAdInfo = row["ad_info"] != null && row["ad_info"].Type != JTokenType.Null;
            var canPlayTok = row["can_play"];
            int canPlay = canPlayTok == null || canPlayTok.Type == JTokenType.Null
                ? 1
                : (TryReadInt(canPlayTok, out int parsedCanPlay) ? parsedCanPlay : 0);
            if (!BilibiliAppFeedRules.ShouldKeepAppRecommendCard(cardGoto, gotoKind, hasAdInfo, canPlay))
                return null;

            var playerArgs = row["player_args"] as JObject;
            var args = row["args"] as JObject;
            if (!TryReadLong(playerArgs?["aid"], out aid) || aid <= 0L)
            {
                if (!TryReadLong(args?["aid"], out aid) || aid <= 0L)
                {
                    string paramStr = row["param"]?.ToString()?.Trim() ?? "";
                    if (!long.TryParse(paramStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out aid) || aid <= 0L)
                        aid = 0L;
                }
            }

            string bvid = TryReadString(row["bvid"]).Trim();
            if (string.IsNullOrEmpty(bvid) && aid > 0L)
                bvid = BilibiliAppFeedRules.AvToBvid(aid);
            if (string.IsNullOrEmpty(bvid)) return null;

            string title = StripHtmlTags(TryReadString(row["title"], bvid));
            var descButton = row["desc_button"] as JObject;
            string rawAuthor = TryReadString(args?["up_name"]).Trim();
            if (string.IsNullOrEmpty(rawAuthor))
                rawAuthor = TryReadString(descButton?["text"]).Trim();
            string author = string.IsNullOrEmpty(rawAuthor) ? "B站UP主" : rawAuthor;

            long authorMid = TryReadLong(args?["up_id"], out long parsedMid) && parsedMid > 0L ? parsedMid : 0L;
            if (authorMid <= 0L)
                BilibiliAppFeedRules.TryExtractSpaceMid(TryReadString(descButton?["uri"]), out authorMid);

            string cover = NormalizeImageUrl(TryReadString(row["cover"]));
            var avatarObj = row["avatar"] as JObject;
            string avatar = NormalizeImageUrl(TryReadString(avatarObj?["cover"]));
            if (string.IsNullOrEmpty(avatar)) avatar = cover;

            double dur = ParseDuration(playerArgs?["duration"]);
            if (dur <= 0d) dur = ParseDuration(row["cover_right_text"]);
            string desc = TryReadString(row["desc"]).Trim();

            int icon1 = TryReadInt(row["cover_left_icon_1"], out int parsedIcon1) ? parsedIcon1 : 0;
            int icon2 = TryReadInt(row["cover_left_icon_2"], out int parsedIcon2) ? parsedIcon2 : 0;
            var metrics = BilibiliAppFeedRules.ParseAppCardMetrics(
                TryReadString(row["cover_left_text_1"]), icon1, TryReadString(row["cover_left_1_content_description"]),
                TryReadString(row["cover_left_text_2"]), icon2, TryReadString(row["cover_left_2_content_description"]));
            var stats = new BilibiliMediaStats
            {
                Views = metrics.Views,
                ViewsText = metrics.ViewsText,
                Danmaku = metrics.Danmaku,
                DanmakuText = metrics.DanmakuText
            };

            return BuildCatalogMedia(
                bvid,
                "https://www.bilibili.com/video/" + bvid,
                title,
                author,
                cover,
                avatar,
                dur,
                desc,
                authorMid,
                stats.HasAny ? stats : null);
        }

        IEnumerator BrowseRecommendWeb(int pageNum, CatalogPage page, int authSnap)
        {
            int freshIdx = ++recommendFreshIdx;
            var qParams = BilibiliAppFeedRules.BuildWebRecommendParams(pageNum, freshIdx, recommendRecentAids);
            JObject json = null;
            long httpCode = 0;
            yield return GetWbiJson("/x/web-interface/wbi/index/top/feed/rcmd", "/x/web-interface/index/top/rcmd", qParams,
                (j, c) => { json = j; httpCode = c; });

            if (AuthVersion != authSnap) yield break;

            var itemsArr = (json?["data"] as JObject)?["item"] as JArray;
            if (itemsArr != null)
            {
                var recentAids = new List<long>(itemsArr.Count);
                foreach (var row in itemsArr.OfType<JObject>())
                {
                    string gotoKind = TryReadString(row["goto"], "av").Trim();
                    if (gotoKind.Length > 0 && gotoKind != "av") continue;
                    var media = ParseArchiveMedia(row);
                    if (media == null) continue;
                    page.Items.Add(media);
                    if ((TryReadLong(row["id"], out long aid) || TryReadLong(row["aid"], out aid)) && aid > 0L)
                        recentAids.Add(aid);
                }
                if (recentAids.Count > 0)
                    BilibiliAppFeedRules.AppendRecentAids(recommendRecentAids, recentAids);
            }

            if (page.Items.Count == 0)
            {
                if (!LoggedIn)
                    yield return BrowsePopular(pageNum, page);
                if (page.Items.Count == 0 && string.IsNullOrEmpty(page.Message))
                    page.Message = FormatNetworkError(httpCode, "无法获取 B站推荐，点此重试");
                yield break;
            }
            page.Next = (pageNum + 1).ToString(CultureInfo.InvariantCulture);
        }

        IEnumerator BrowsePopular(int pageNum, CatalogPage page)
        {
            string url = $"{ApiOrigin}/x/web-interface/popular?pn={pageNum}&ps=20";
            JObject json = null;
            long httpCode = 0;
            yield return SendJsonGet(url, (j, c, _, __) => { json = j; httpCode = c; });

            if (json == null || ((int?)json["code"] ?? -1) != 0)
            {
                page.Message = FormatNetworkError(httpCode, "无法获取 B站热门，点此重试");
                yield break;
            }
            var data = json["data"] as JObject;
            var list = data?["list"] as JArray;
            if (list != null)
            {
                foreach (var row in list.OfType<JObject>())
                {
                    var media = ParseArchiveMedia(row);
                    if (media != null) page.Items.Add(media);
                }
            }
            bool noMore = (bool?)data?["no_more"] == true;
            page.Next = (!noMore && page.Items.Count > 0) ? (pageNum + 1).ToString(CultureInfo.InvariantCulture) : "";
        }

        IEnumerator FetchRanking(int ridNum, Action<List<JObject>, long> done) =>
            FetchRanking(ridNum, (rows, code, _) => done(rows, code));

        IEnumerator FetchRanking(int ridNum, Action<List<JObject>, long, int> done)
        {
            if (regionRankCache.TryGetValue(ridNum, out var cached) &&
                (Time.unscaledTime - cached.fetchedAt) < RegionRankCacheTtlSeconds)
            {
                done(cached.rows, 200, 0);
                yield break;
            }
            int authSnap = AuthVersion;
            JObject rankJson = null;
            long code = 0;
            yield return SendJsonGet($"{ApiOrigin}/x/web-interface/ranking/v2?rid={ridNum}&type=all",
                (j, c, _, __) => { rankJson = j; code = c; }, timeoutSec: 6);
            int apiCode = TryReadInt(rankJson?["code"], out int parsedApiCode) ? parsedApiCode : -1;
            var rows = apiCode == 0 ? ((rankJson?["data"] as JObject)?["list"] as JArray)?.OfType<JObject>().ToList() : null;
            if (authSnap == AuthVersion && rows != null && rows.Count > 0)
            {
                if (regionRankCache.Count > 32) regionRankCache.Clear();
                regionRankCache[ridNum] = (Time.unscaledTime, rows);
            }
            done(rows, code, apiCode);
        }

        IEnumerator FetchRegionArchiveRows(int ridNum, int pageNum, int pageSize, List<JObject> output, Action<long> lastCode)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long code = 0;
            List<JObject> cachedRankRows = null;
            yield return FetchRanking(ridNum, (rows, c) => { cachedRankRows = rows; code = c; });
            int fullRankPages = 0;
            if (cachedRankRows != null && cachedRankRows.Count > 0)
            {
                fullRankPages = cachedRankRows.Count / pageSize;
                int start = (pageNum - 1) * pageSize;
                for (int i = start; i < cachedRankRows.Count && output.Count < pageSize; i++)
                {
                    var row = cachedRankRows[i];
                    string bv = ((string)row["bvid"] ?? "").Trim();
                    if (!string.IsNullOrEmpty(bv) && seen.Add(bv))
                        output.Add(row);
                }
            }

            // 2. Bilibili new region feed (/x/web-interface/region/feed/rcmd) with mapped channel IDs.
            // Replaces deprecated dynamic/region (-404) and non-paginating newlist (pn>=2 repeats pn=1).
            int feedRid = CatalogPaginationRules.MapBilibiliRegionFeedId(ridNum);
            if (output.Count < pageSize && feedRid > 0)
            {
                int displayId = ++regionFeedDisplayId;
                var feedParams = new Dictionary<string, string>
                {
                    ["display_id"] = displayId.ToString(CultureInfo.InvariantCulture),
                    ["request_cnt"] = Math.Max(16, pageSize).ToString(CultureInfo.InvariantCulture),
                    ["from_region"] = feedRid.ToString(CultureInfo.InvariantCulture)
                };
                JObject feedJson = null;
                yield return GetWbiJson("/x/web-interface/region/feed/rcmd", "/x/web-interface/region/feed/rcmd", feedParams,
                    (j, c) => { feedJson = j; if (c != 0) code = c; }, timeoutSec: 6);
                var feedArchives = (feedJson?["data"] as JObject)?["archives"] as JArray;
                if (feedArchives != null)
                {
                    foreach (var row in feedArchives.OfType<JObject>())
                    {
                        string gotoKind = TryReadString(row["goto"]);
                        if (gotoKind.Length > 0 && gotoKind != "av") continue;
                        string bv = TryReadString(row["bvid"]).Trim();
                        if (!string.IsNullOrEmpty(bv) && seen.Add(bv))
                        {
                            output.Add(row);
                            if (output.Count >= pageSize) break;
                        }
                    }
                }
            }

            // 3. Legacy dynamic/region fallback (only when region/feed/rcmd is unavailable)
            if (output.Count < pageSize)
            {
                int dynPage = Math.Max(1, pageNum - fullRankPages);
                JObject dynJson = null;
                yield return SendJsonGet($"{ApiOrigin}/x/web-interface/dynamic/region?rid={ridNum}&ps={Math.Max(20, pageSize)}&pn={dynPage}",
                    (j, c, _, __) => { dynJson = j; if (c != 0) code = c; }, timeoutSec: 6);
                var dynArchives = (dynJson?["data"] as JObject)?["archives"] as JArray;
                if (dynArchives != null)
                {
                    foreach (var row in dynArchives.OfType<JObject>())
                    {
                        string bv = ((string)row["bvid"] ?? "").Trim();
                        if (!string.IsNullOrEmpty(bv) && seen.Add(bv))
                        {
                            output.Add(row);
                            if (output.Count >= pageSize) break;
                        }
                    }
                }
            }

            // 4. Legacy newlist fallback (pn>=2 repeats pn=1 on live Bilibili, so only query once after ranking)
            int nlPage = Math.Max(1, pageNum - fullRankPages);
            if (output.Count < pageSize && nlPage == 1)
            {
                JObject nlJson = null;
                yield return SendJsonGet($"{ApiOrigin}/x/web-interface/newlist?rid={ridNum}&ps={Math.Max(20, pageSize)}&pn=1",
                    (j, c, _, __) => { nlJson = j; if (c != 0) code = c; }, timeoutSec: 6);
                var nlArchives = (nlJson?["data"] as JObject)?["archives"] as JArray;
                if (nlArchives != null)
                {
                    foreach (var row in nlArchives.OfType<JObject>())
                    {
                        string bv = ((string)row["bvid"] ?? "").Trim();
                        if (!string.IsNullOrEmpty(bv) && seen.Add(bv))
                        {
                            output.Add(row);
                            if (output.Count >= pageSize) break;
                        }
                    }
                }
            }

            // 5. Classic ranking/region fallback (first page only so later pages never loop on static ranking rows)
            if (output.Count == 0 && pageNum == 1)
            {
                JObject regJson = null;
                yield return SendJsonGet($"{ApiOrigin}/x/web-interface/ranking/region?rid={ridNum}&day=3",
                    (j, c, _, __) => { regJson = j; if (c != 0) code = c; }, timeoutSec: 6);
                if (regJson?["data"] is JArray regList)
                {
                    foreach (var row in regList.OfType<JObject>())
                    {
                        string bv = ((string)row["bvid"] ?? "").Trim();
                        if (!string.IsNullOrEmpty(bv) && seen.Add(bv))
                        {
                            output.Add(row);
                            if (output.Count >= pageSize) break;
                        }
                    }
                }
            }

            lastCode?.Invoke(code);
        }

        IEnumerator BrowsePartition(int ridNum, int pageNum, CatalogPage page)
        {
            var rows = new List<JObject>();
            long code = 0;
            yield return FetchRegionArchiveRows(ridNum, pageNum, 16, rows, c => code = c);
            foreach (var row in rows)
            {
                var media = ParseArchiveMedia(row);
                if (media != null) page.Items.Add(media);
            }
            if (page.Items.Count == 0)
                page.Message = FormatNetworkError(code, "该分区暂无内容，点此重试");
            else
                page.Next = (pageNum + 1).ToString(CultureInfo.InvariantCulture);
        }

        IEnumerator BrowseDynamic(string rawCursor, CatalogPage page)
        {
            if (!LoggedIn)
            {
                page.Message = "请到设置扫码登录 B站后查看动态";
                yield break;
            }
            int authSnap = AuthVersion;
            int verifiedSnap = navVerifiedEpoch;
            string url = ApiOrigin + "/x/polymer/web-dynamic/v1/feed/all?type=video";
            if (!string.IsNullOrEmpty(rawCursor))
                url += "&offset=" + Uri.EscapeDataString(rawCursor);

            JObject json = null;
            long httpCode = 0;
            yield return SendJsonGet(url, (j, c, _, __) => { json = j; httpCode = c; });
            if (AuthVersion != authSnap) yield break;

            if (json == null)
            {
                page.Message = FormatNetworkError(httpCode, "动态加载失败，点此重试");
                yield break;
            }
            int code = TryReadInt(json["code"], out int dynCode) ? dynCode : -1;
            if (code == -101)
            {
                bool revoked = false;
                yield return ConfirmUnauthenticatedAndClear("feed_dynamic", authSnap, verifiedSnap, r => revoked = r);
                page.Message = revoked ? "B站登录已过期，请到设置重新扫码" : "B站登录态校验波动，点此重试";
                yield break;
            }
            if (code != 0)
            {
                page.Message = TryReadString(json["message"], "动态加载失败");
                yield break;
            }

            var data = json["data"] as JObject;
            var items = data?["items"] as JArray;
            if (items != null)
            {
                foreach (var dyn in items.OfType<JObject>())
                {
                    var modules = dyn["modules"] as JObject;
                    var authorMod = modules?["module_author"] as JObject;
                    var archive = modules?["module_dynamic"]?["major"]?["archive"] as JObject;
                    if (archive == null) continue;
                    string bvid = ((string)archive["bvid"] ?? "").Trim();
                    if (string.IsNullOrEmpty(bvid)) continue;
                    string author = ((string)authorMod?["name"] ?? "关注UP").Trim();
                    long authorMid = TryReadLong(authorMod?["mid"], out long parsedDynMid) ? parsedDynMid : 0L;
                    string avatar = NormalizeImageUrl((string)authorMod?["face"]);
                    string cover = NormalizeImageUrl((string)archive["cover"]);
                    string title = StripHtmlTags((string)archive["title"] ?? bvid);
                    double dur = ParseDuration(archive["duration_text"]);
                    string desc = (string)archive["desc"] ?? "";
                    var archiveStat = archive["stat"] as JObject;
                    var moduleStat = modules?["module_stat"] as JObject;
                    string dynPlayText = TryReadString(archiveStat?["play"]).Trim();
                    string dynDmText = TryReadString(archiveStat?["danmaku"]).Trim();
                    long dynPub = TryReadLong(authorMod?["pub_ts"], out long parsedDynPub) && parsedDynPub > 0L ? parsedDynPub : 0L;
                    var dynStats = new BilibiliMediaStats
                    {
                        Views = ReadStatCount(archiveStat?["play"]),
                        Danmaku = ReadStatCount(archiveStat?["danmaku"]),
                        ViewsText = dynPlayText,
                        DanmakuText = dynDmText,
                        Replies = ReadStatCount((moduleStat?["comment"] as JObject)?["count"]),
                        Likes = ReadStatCount((moduleStat?["like"] as JObject)?["count"]),
                        Shares = ReadStatCount((moduleStat?["forward"] as JObject)?["count"]),
                        PubDateUtc = dynPub
                    };
                    page.Items.Add(BuildCatalogMedia(
                        bvid, "https://www.bilibili.com/video/" + bvid, title, author, cover, avatar, dur, desc, authorMid,
                        dynStats.HasAny ? dynStats : null));
                }
            }

            bool hasMore = (bool?)data?["has_more"] == true;
            string nextOffset = ((string)data?["offset"] ?? "").Trim();
            page.Next = (hasMore && !string.IsNullOrEmpty(nextOffset) && nextOffset != rawCursor) ? nextOffset : "";
        }

        IEnumerator BrowseHistory(string rawCursor, CatalogPage page)
        {
            if (!LoggedIn)
            {
                page.Message = "请到设置扫码登录 B站后查看观看历史";
                yield break;
            }

            int authSnap = AuthVersion;
            int verifiedSnap = navVerifiedEpoch;
            string url = ApiOrigin + "/x/web-interface/history/cursor?type=archive&ps=20";
            if (!string.IsNullOrEmpty(rawCursor))
            {
                string[] parts = rawCursor.Split(':');
                if (parts.Length == 2 &&
                    long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long curMax) &&
                    long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long curViewAt))
                {
                    url += $"&max={curMax}&view_at={curViewAt}";
                }
            }

            JObject json = null;
            long httpCode = 0;
            yield return SendJsonGet(url, (j, c, _, __) => { json = j; httpCode = c; });
            if (AuthVersion != authSnap) yield break;

            if (json == null)
            {
                page.Message = FormatNetworkError(httpCode, "观看历史加载失败，点此重试");
                yield break;
            }
            int code = TryReadInt(json["code"], out int histCode) ? histCode : -1;
            if (code == -101)
            {
                bool revoked = false;
                yield return ConfirmUnauthenticatedAndClear("feed_history", authSnap, verifiedSnap, r => revoked = r);
                page.Message = revoked ? "B站登录已过期，请到设置重新扫码" : "B站登录态校验波动，点此重试";
                yield break;
            }
            if (code != 0)
            {
                page.Message = TryReadString(json["message"], "观看历史加载失败");
                yield break;
            }

            var data = json["data"] as JObject;
            var list = data?["list"] as JArray;
            if (list != null)
            {
                foreach (var row in list.OfType<JObject>())
                {
                    var hist = row["history"] as JObject;
                    string business = ((string)hist?["business"] ?? "").Trim().ToLowerInvariant();
                    string bvid = ((string)hist?["bvid"] ?? "").Trim();
                    long epId = (long?)hist?["epid"] ?? 0L;
                    int histPage = (int?)hist?["page"] ?? 1;

                    string uri;
                    string idFallback;
                    if (epId > 0 && (business == "pgc" || string.IsNullOrEmpty(bvid)))
                    {
                        uri = "https://www.bilibili.com/bangumi/play/ep" + epId;
                        idFallback = "ep" + epId;
                    }
                    else if (!string.IsNullOrEmpty(bvid))
                    {
                        uri = "https://www.bilibili.com/video/" + bvid + (histPage > 1 ? "?p=" + histPage : "");
                        idFallback = bvid;
                    }
                    else
                    {
                        continue;
                    }

                    string title = StripHtmlTags((string)row["title"] ?? idFallback);
                    string author = ((string)row["author_name"] ?? (epId > 0 ? "哔哩哔哩番剧" : "B站UP主")).Trim();
                    long authorMid = (epId > 0 && (business == "pgc" || string.IsNullOrEmpty(bvid)))
                        ? 0L
                        : (TryReadLong(row["author_mid"], out long parsedHistMid) ? parsedHistMid : 0L);
                    string cover = NormalizeImageUrl((string)row["cover"]);
                    string avatar = NormalizeImageUrl((string)row["author_face"] ?? (string)row["cover"]);
                    double dur = ParseDuration(row["duration"]);
                    long progress = (long?)row["progress"] ?? 0L;
                    long histCid = (long?)hist?["cid"] ?? 0L;
                    if (progress != 0)
                        author = string.IsNullOrEmpty(author) ? FormatProgressHint(progress) : $"{author} · {FormatProgressHint(progress)}";

                    var item = BuildCatalogMedia(idFallback, uri, title, author, cover, avatar, dur, "", authorMid);
                    if (histCid > 0) item.BilibiliCid = histCid;
                    if (progress > 0 && (dur <= 0 || progress < dur - 2))
                        item.ResumeSeconds = progress;
                    page.Items.Add(item);
                }
            }

            var cursorObj = data?["cursor"] as JObject;
            long nextMax = (long?)cursorObj?["max"] ?? 0L;
            long nextViewAt = (long?)cursorObj?["view_at"] ?? 0L;
            string nextCursor = (nextMax > 0 && nextViewAt > 0) ? $"{nextMax}:{nextViewAt}" : "";
            bool hadRows = list != null && list.Count > 0;
            page.Next = (hadRows && !string.IsNullOrEmpty(nextCursor) && nextCursor != rawCursor) ? nextCursor : "";
        }

        IEnumerator BrowseWatchLater(int pageNum, CatalogPage page)
        {
            if (!LoggedIn)
            {
                page.Message = "请到设置扫码登录 B站后查看稍后再看";
                yield break;
            }
            if (pageNum > 1)
            {
                page.Next = "";
                yield break;
            }

            int authSnap = AuthVersion;
            int verifiedSnap = navVerifiedEpoch;
            string url = ApiOrigin + "/x/v2/history/toview/web";
            JObject json = null;
            long httpCode = 0;
            yield return SendJsonGet(url, (j, c, _, __) => { json = j; httpCode = c; });
            if (AuthVersion != authSnap) yield break;

            if (json == null)
            {
                page.Message = FormatNetworkError(httpCode, "稍后再看加载失败，点此重试");
                yield break;
            }
            int code = TryReadInt(json["code"], out int tvCode) ? tvCode : -1;
            if (code == -101)
            {
                bool revoked = false;
                yield return ConfirmUnauthenticatedAndClear("feed_watchlater", authSnap, verifiedSnap, r => revoked = r);
                page.Message = revoked ? "B站登录已过期，请到设置重新扫码" : "B站登录态校验波动，点此重试";
                yield break;
            }
            if (code != 0)
            {
                page.Message = TryReadString(json["message"], "稍后再看加载失败");
                yield break;
            }

            var dataObj = json["data"] as JObject;
            var list = dataObj?["list"] as JArray;
            if (list != null)
            {
                foreach (var row in list.OfType<JObject>())
                {
                    string bvid = ((string)row["bvid"] ?? "").Trim();
                    if (string.IsNullOrEmpty(bvid)) continue;
                    var owner = row["owner"] as JObject;
                    string title = StripHtmlTags((string)row["title"] ?? bvid);
                    string author = ((string)owner?["name"] ?? "B站UP主").Trim();
                    long authorMid = TryReadLong(owner?["mid"], out long parsedTvMid) ? parsedTvMid : 0L;
                    string cover = NormalizeImageUrl((string)row["pic"]);
                    string avatar = NormalizeImageUrl((string)owner?["face"] ?? (string)row["pic"]);
                    double dur = ParseDuration(row["duration"]);
                    var pageTok = row["page"];
                    int watchPage = pageTok is JObject pageObj
                        ? ((int?)pageObj["page"] ?? 1)
                        : ((int?)pageTok ?? 1);
                    double pageDur = pageTok is JObject pObj ? ParseDuration(pObj["duration"]) : 0d;
                    if (pageDur > 0) dur = pageDur;
                    long watchCid = (long?)row["cid"] ?? (pageTok is JObject pCidObj ? ((long?)pCidObj["cid"] ?? 0L) : 0L);
                    long progress = (long?)row["progress"] ?? 0L;
                    if (progress != 0)
                        author = string.IsNullOrEmpty(author) ? FormatProgressHint(progress) : $"{author} · {FormatProgressHint(progress)}";
                    string uri = "https://www.bilibili.com/video/" + bvid + (watchPage > 1 ? "?p=" + watchPage : "");
                    string desc = (string)row["desc"] ?? "";
                    var watchStats = ParseArchiveStats(row["stat"] as JObject, row);
                    var item = BuildCatalogMedia(bvid, uri, title, author, cover, avatar, dur, desc, authorMid, watchStats);
                    if (watchCid > 0) item.BilibiliCid = watchCid;
                    if (progress > 0 && (dur <= 0 || progress < dur - 2))
                        item.ResumeSeconds = progress;
                    page.Items.Add(item);
                }
            }

            page.Next = "";
        }

        public IEnumerator EnsureFavoriteFolders(Action<bool> done = null, bool refresh = false)
        {
            if (!LoggedIn)
            {
                favoriteFolders.Clear();
                favFoldersLoaded = false;
                done?.Invoke(false);
                yield break;
            }
            int authSnap = AuthVersion;
            int verifiedSnap = navVerifiedEpoch;
            if (Mid <= 0)
            {
                JObject nav = null;
                long navHttp = 0;
                yield return FetchNavDeduplicated(forceRefresh: true, (j, c) => { nav = j; navHttp = c; }, timeoutSec: 8);
                if (!LoggedIn)
                {
                    done?.Invoke(false);
                    yield break;
                }
                if (AuthVersion != authSnap)
                {
                    // Another concurrent startup check (e.g. VerifyPersistedSession) may have just recovered Mid from 0.
                    // Adopt the new auth generation if still logged in with a valid Mid; otherwise bail cleanly.
                    if (Mid <= 0)
                    {
                        done?.Invoke(false);
                        yield break;
                    }
                    authSnap = AuthVersion;
                    verifiedSnap = navVerifiedEpoch;
                }
                else
                {
                    if (TryParseVerifiedNav(nav, navHttp, out var verifiedNavData, out _))
                    {
                        SyncVerifiedNavIdentity(verifiedNavData);
                        authSnap = AuthVersion;
                        verifiedSnap = navVerifiedEpoch;
                    }
                    else if (IsExplicitUnauthenticatedNav(nav, navHttp))
                    {
                        yield return ConfirmUnauthenticatedAndClear("fav_nav_mid_lookup", authSnap, verifiedSnap, null);
                        done?.Invoke(false);
                        yield break;
                    }
                }
            }
            long midSnap = Mid;
            if (midSnap <= 0)
            {
                done?.Invoke(false);
                yield break;
            }
            if (!refresh && favFoldersLoaded && favFoldersAuthVersion == authSnap && favoriteFolders.Count > 0)
            {
                done?.Invoke(true);
                yield break;
            }

            var fetched = new List<BilibiliFavFolder>();
            var seenIds = new HashSet<long>();
            bool primaryComplete = false;

            // Primary: PiliPlus / Bilibili web paginated folder list (/x/v3/fav/folder/created/list).
            // Build locally and only commit if AuthVersion/Mid remained unchanged and pagination completed cleanly.
            for (int pn = 1; pn <= 20; pn++)
            {
                string pageUrl = $"{ApiOrigin}/x/v3/fav/folder/created/list?pn={pn}&ps=20&up_mid={midSnap}";
                JObject pageJson = null;
                yield return SendJsonGet(pageUrl, (j, _, __, ___) => pageJson = j);
                if (AuthVersion != authSnap || Mid != midSnap || !LoggedIn)
                {
                    done?.Invoke(false);
                    yield break;
                }

                int pageCode = TryReadInt(pageJson?["code"], out int parsedPageCode) ? parsedPageCode : -1;
                if (pageCode == -101)
                {
                    yield return ConfirmUnauthenticatedAndClear("fav_folders_list", authSnap, verifiedSnap, null);
                    done?.Invoke(false);
                    yield break;
                }
                if (pageCode != 0)
                    break;

                var pageData = pageJson["data"] as JObject;
                if (pageData == null)
                    break;

                var pageList = pageData["list"] as JArray;
                int declaredCount = (int?)pageData["count"] ?? -1;
                if (pageList == null)
                {
                    if (pn == 1 && declaredCount == 0)
                        primaryComplete = true;
                    break;
                }

                int addedThisPage = 0;
                foreach (var row in pageList.OfType<JObject>())
                {
                    long id = (long?)row["id"] ?? 0L;
                    if (id <= 0 || !seenIds.Add(id)) continue;
                    fetched.Add(new BilibiliFavFolder
                    {
                        Id = id,
                        Title = ((string)row["title"] ?? "默认收藏夹").Trim(),
                        Cover = NormalizeImageUrl((string)row["cover"]),
                        MediaCount = (int?)row["media_count"] ?? 0
                    });
                    addedThisPage++;
                }

                bool hasMore = (bool?)pageData["has_more"] == true;
                if (declaredCount >= 0 && fetched.Count >= declaredCount)
                {
                    primaryComplete = true;
                    break;
                }
                if (!hasMore)
                {
                    // Guard against contradictory pagination (missing/false has_more while count declares more folders).
                    if (declaredCount < 0 || fetched.Count >= declaredCount || pageList.Count == 0)
                        primaryComplete = true;
                    break;
                }
                if (addedThisPage == 0)
                {
                    // Stalled/duplicate page while Bilibili still reports has_more: fall back to list-all instead of caching partial data.
                    break;
                }
            }

            if (primaryComplete)
            {
                if (AuthVersion != authSnap || Mid != midSnap || !LoggedIn)
                {
                    done?.Invoke(false);
                    yield break;
                }
                favoriteFolders.Clear();
                favoriteFolders.AddRange(fetched);
                favFoldersLoaded = true;
                favFoldersAuthVersion = authSnap;
                done?.Invoke(true);
                yield break;
            }

            // Fallback: /x/v3/fav/folder/created/list-all (also covers incomplete primary pagination or null data)
            string fallbackUrl = $"{ApiOrigin}/x/v3/fav/folder/created/list-all?up_mid={midSnap}";
            JObject json = null;
            yield return SendJsonGet(fallbackUrl, (j, _, __, ___) => json = j);
            if (AuthVersion != authSnap || Mid != midSnap || !LoggedIn)
            {
                done?.Invoke(false);
                yield break;
            }

            int code = TryReadInt(json?["code"], out int fbCode) ? fbCode : -1;
            if (code == -101)
            {
                yield return ConfirmUnauthenticatedAndClear("fav_folders_list_all", authSnap, verifiedSnap, null);
                done?.Invoke(false);
                yield break;
            }

            if (code == 0)
            {
                var fbFetched = new List<BilibiliFavFolder>();
                var fbSeen = new HashSet<long>();
                var fbData = json["data"] as JObject;
                var list = fbData?["list"] as JArray;
                if (list != null)
                {
                    foreach (var row in list.OfType<JObject>())
                    {
                        long id = (long?)row["id"] ?? 0L;
                        if (id <= 0 || !fbSeen.Add(id)) continue;
                        fbFetched.Add(new BilibiliFavFolder
                        {
                            Id = id,
                            Title = ((string)row["title"] ?? "默认收藏夹").Trim(),
                            Cover = NormalizeImageUrl((string)row["cover"]),
                            MediaCount = (int?)row["media_count"] ?? 0
                        });
                    }
                }
                if (fbFetched.Count > 0 || fetched.Count == 0)
                {
                    favoriteFolders.Clear();
                    favoriteFolders.AddRange(fbFetched);
                    favFoldersLoaded = true;
                    favFoldersAuthVersion = authSnap;
                    done?.Invoke(true);
                    yield break;
                }
            }

            // If fallback also failed or returned empty while primary loaded page 1+, return partial items without caching as complete.
            if (fetched.Count > 0)
            {
                favoriteFolders.Clear();
                favoriteFolders.AddRange(fetched);
                favFoldersLoaded = false;
                done?.Invoke(true);
                yield break;
            }

            done?.Invoke(false);
        }

        IEnumerator BrowseAccountFavorites(string favFolderId, int pageNum, CatalogPage page, string keyword = "", bool exactFolder = false)
        {
            if (!LoggedIn)
            {
                page.Message = "请到设置登录 B站后查看 B站账号收藏";
                yield break;
            }

            int authSnap = AuthVersion;
            long midSnap = Mid;
            bool foldersOk = false;
            yield return EnsureFavoriteFolders(ok => foldersOk = ok);
            if (midSnap <= 0 && Mid > 0)
            {
                authSnap = AuthVersion;
                midSnap = Mid;
            }
            if (AuthVersion != authSnap || Mid != midSnap)
                yield break;
            if (!LoggedIn)
            {
                page.Message = "B站登录已过期，请到设置重新扫码";
                yield break;
            }
            if (!foldersOk || favoriteFolders.Count == 0)
            {
                page.Message = foldersOk ? "当前 B站账号暂无收藏夹" : "读取 B站账号收藏夹失败，点此重试";
                yield break;
            }

            long mediaId;
            if (!string.IsNullOrWhiteSpace(favFolderId) &&
                long.TryParse(favFolderId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long requestedId) &&
                favoriteFolders.Any(f => f.Id == requestedId))
            {
                mediaId = requestedId;
            }
            else if (exactFolder)
            {
                page.Message = "收藏夹已变更，请返回刷新";
                yield break;
            }
            else
            {
                mediaId = favoriteFolders[0].Id;
            }

            int verifiedSnap = navVerifiedEpoch;
            string url = $"{ApiOrigin}/x/v3/fav/resource/list?media_id={mediaId}&pn={pageNum}&ps=20&order=mtime&type=0&tid=0&platform=web";
            if (!string.IsNullOrWhiteSpace(keyword))
                url += "&keyword=" + Uri.EscapeDataString(keyword.Trim());
            JObject json = null;
            long httpCode = 0;
            yield return SendJsonGet(url, (j, c, _, __) => { json = j; httpCode = c; });
            if (AuthVersion != authSnap || Mid != midSnap)
                yield break;

            if (json == null)
            {
                page.Message = FormatNetworkError(httpCode, "读取 B站账号收藏失败，点此重试");
                yield break;
            }
            int code = TryReadInt(json["code"], out int favResCode) ? favResCode : -1;
            if (code == -101)
            {
                bool revoked = false;
                yield return ConfirmUnauthenticatedAndClear("fav_resource_list", authSnap, verifiedSnap, r => revoked = r);
                page.Message = revoked ? "B站登录已过期，请到设置重新扫码" : "B站登录态校验波动，点此重试";
                yield break;
            }
            if (code != 0)
            {
                page.Message = TryReadString(json["message"], "读取 B站账号收藏失败");
                yield break;
            }

            var data = json["data"] as JObject;
            var medias = data?["medias"] as JArray;
            if (medias != null)
            {
                foreach (var row in medias.OfType<JObject>())
                {
                    // attr == 9 indicates an invalidated/deleted Bilibili archive.
                    int attr = (int?)row["attr"] ?? 0;
                    if (attr == 9) continue;
                    string bvid = ((string)row["bvid"] ?? (string)row["bv_id"] ?? "").Trim();
                    if (string.IsNullOrEmpty(bvid)) continue;
                    var upper = row["upper"] as JObject;
                    string title = StripHtmlTags((string)row["title"] ?? bvid);
                    string author = ((string)upper?["name"] ?? "B站UP主").Trim();
                    long authorMid = TryReadLong(upper?["mid"], out long parsedFavMid) ? parsedFavMid : 0L;
                    string cover = NormalizeImageUrl((string)row["cover"]);
                    string avatar = NormalizeImageUrl((string)upper?["face"] ?? (string)row["cover"]);
                    double dur = ParseDuration(row["duration"]);
                    string intro = (string)row["intro"] ?? "";
                    var cnt = row["cnt_info"] as JObject;
                    long favReply = ReadStatCount(cnt?["reply"]);
                    long favPub = TryReadLong(row["pubtime"], out long parsedFavPub) && parsedFavPub > 0L ? parsedFavPub : 0L;
                    var favStats = new BilibiliMediaStats
                    {
                        Views = ReadStatCount(cnt?["play"]),
                        Danmaku = ReadStatCount(cnt?["danmaku"]),
                        // fav/resource/list often returns 0 for reply even on active videos; only trust positive values.
                        Replies = favReply > 0L ? favReply : -1L,
                        Likes = ReadStatCount(cnt?["thumb_up"]),
                        Favorites = ReadStatCount(cnt?["collect"]),
                        PubDateUtc = favPub
                    };
                    var favorite = BuildCatalogMedia(
                        bvid, "https://www.bilibili.com/video/" + bvid, title, author, cover, avatar, dur, intro, authorMid,
                        favStats.HasAny ? favStats : null);
                    favorite.BilibiliPartCount = TryReadInt(row["page"], out int parts) ? parts : 0;
                    page.Items.Add(favorite);
                }
            }

            // Preserve pagination whenever Bilibili reports has_more, even if every item on this page was attr == 9.
            bool hasMore = (bool?)data?["has_more"] == true;
            page.Next = hasMore ? (pageNum + 1).ToString(CultureInfo.InvariantCulture) : "";
        }

        public IEnumerator ResolveAuthorIdentity(CatalogMedia media, Action<long, string, string, string> done)
        {
            if (media == null || !string.Equals(media.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
            {
                done?.Invoke(0L, "", "", "仅支持查看 B站 UP主主页");
                yield break;
            }
            if (media.AuthorMid > 0)
            {
                done?.Invoke(media.AuthorMid, CleanAuthorDisplayName(media.Author), media.Avatar ?? "", "");
                yield break;
            }
            if (IsPgcUri(media.Uri))
            {
                done?.Invoke(0L, "", "", "番剧/影视内容无 UP主投稿主页");
                yield break;
            }

            ViewInfo info = null;
            string error = null;
            yield return FetchViewInfo(media.Uri, (v, e) => { info = v; error = e; });
            if (info != null && (info.IsPgc || info.RedirectEpId > 0))
            {
                done?.Invoke(0L, "", "", "番剧/影视内容无 UP主投稿主页");
                yield break;
            }
            if (info != null && info.AuthorMid > 0)
            {
                media.AuthorMid = info.AuthorMid;
                if (string.IsNullOrEmpty(media.Avatar) && !string.IsNullOrEmpty(info.AvatarUrl))
                    media.Avatar = info.AvatarUrl;
                string resolvedName = !string.IsNullOrEmpty(info.Author) ? info.Author : CleanAuthorDisplayName(media.Author);
                string resolvedAvatar = !string.IsNullOrEmpty(info.AvatarUrl) ? info.AvatarUrl : (media.Avatar ?? "");
                done?.Invoke(info.AuthorMid, resolvedName, resolvedAvatar, "");
                yield break;
            }
            done?.Invoke(0L, "", "", string.IsNullOrEmpty(error) ? "无法识别该视频的 UP主信息" : error);
        }

        public IEnumerator FetchUploaderCard(long mid, Action<BilibiliUploaderCard> done)
        {
            if (mid <= 0)
            {
                done?.Invoke(null);
                yield break;
            }
            yield return EnsureVisitorCookies();
            string url = $"{ApiOrigin}/x/web-interface/card?mid={mid}";
            string spaceReferer = $"https://space.bilibili.com/{mid}/video";
            JObject json = null;
            yield return SendJsonGet(url, (j, _, __, ___) => json = j, timeoutSec: 8, refererOverride: spaceReferer);

            if (json == null || !TryReadInt(json["code"], out int code) || code != 0)
            {
                done?.Invoke(null);
                yield break;
            }
            var data = json["data"] as JObject;
            var cardObj = data?["card"] as JObject;
            if (cardObj == null)
            {
                done?.Invoke(null);
                yield break;
            }
            var card = new BilibiliUploaderCard
            {
                Mid = mid,
                Name = TryReadString(cardObj["name"]).Trim(),
                Avatar = NormalizeImageUrl(TryReadString(cardObj["face"])),
                ArchiveCount = TryReadInt(data["archive_count"], out int ac) ? ac : -1,
                Fans = TryReadLong(cardObj["fans"], out long fans) ? fans : -1L
            };
            done?.Invoke(card);
        }

        IEnumerator BrowseUploaderVideos(CatalogBrowseState state, int pageNum, CatalogPage page)
        {
            long mid = state.UploaderMid;
            if (mid <= 0)
            {
                page.Message = "未指定 UP主信息";
                yield break;
            }

            string order = state.UploaderOrder switch
            {
                "click" => "click",
                "stow" => "stow",
                _ => "pubdate"
            };
            const int pageSize = 24;
            var qParams = new Dictionary<string, string>
            {
                ["mid"] = mid.ToString(CultureInfo.InvariantCulture),
                ["ps"] = pageSize.ToString(CultureInfo.InvariantCulture),
                ["pn"] = pageNum.ToString(CultureInfo.InvariantCulture),
                ["tid"] = "0",
                ["order"] = order,
                ["platform"] = "web",
                ["web_location"] = "1550101"
            };
            string spaceReferer = $"https://space.bilibili.com/{mid}/video";

            JObject json = null;
            long httpCode = 0;
            yield return GetWbiJson("/x/space/wbi/arc/search", null, qParams,
                (j, c) => { json = j; httpCode = c; }, timeoutSec: 10, refererOverride: spaceReferer);

            int apiCode = TryReadInt(json?["code"], out int parsedCode) ? parsedCode : -1;
            if (!LoggedIn && (httpCode == 412 || apiCode == -352 || apiCode == -412))
            {
                page.Message = "查看 UP主投稿请先登录 B站账号";
                yield break;
            }
            if (json == null)
            {
                page.Message = FormatNetworkError(httpCode, "UP主投稿加载失败，点此重试");
                yield break;
            }
            if (apiCode != 0)
            {
                if (apiCode == -799 || apiCode == -352 || apiCode == -412)
                    page.Message = LoggedIn ? "请求触发 B站风控限流，请稍后重试" : "查看 UP主投稿请先登录 B站账号";
                else
                    page.Message = TryReadString(json["message"], "UP主投稿加载失败");
                yield break;
            }

            var data = json["data"] as JObject;
            var listObj = data?["list"] as JObject;
            var vlist = listObj?["vlist"] as JArray;
            string fallbackAvatar = NormalizeImageUrl(state.UploaderAvatar);
            if (vlist != null)
            {
                foreach (var row in vlist.OfType<JObject>())
                {
                    string bvid = TryReadString(row["bvid"]).Trim();
                    if (string.IsNullOrEmpty(bvid)) continue;
                    string title = StripHtmlTags(TryReadString(row["title"], bvid));
                    string author = TryReadString(row["author"], state.UploaderName).Trim();
                    if (string.IsNullOrEmpty(author)) author = string.IsNullOrEmpty(state.UploaderName) ? "B站UP主" : state.UploaderName;
                    long rowMid = TryReadLong(row["mid"], out long parsedMid) && parsedMid > 0 ? parsedMid : mid;
                    string cover = NormalizeImageUrl(TryReadString(row["pic"]));
                    double dur = ParseDuration(row["length"]);
                    string desc = TryReadString(row["description"]);
                    long upCreated = TryReadLong(row["created"], out long parsedCreated) && parsedCreated > 0L ? parsedCreated : 0L;
                    var upStats = new BilibiliMediaStats
                    {
                        Views = ReadStatCount(row["play"]),
                        Danmaku = ReadStatCount(row["video_review"]),
                        Replies = ReadStatCount(row["comment"]),
                        PubDateUtc = upCreated
                    };
                    page.Items.Add(BuildCatalogMedia(
                        bvid, "https://www.bilibili.com/video/" + bvid, title, author,
                        cover, !string.IsNullOrEmpty(fallbackAvatar) ? fallbackAvatar : cover,
                        dur, desc, rowMid, upStats.HasAny ? upStats : null));
                }
            }

            var pageObj = data?["page"] as JObject;
            int totalCount = TryReadInt(pageObj?["count"], out int parsedCount) ? parsedCount : -1;
            if (totalCount >= 0)
                state.UploaderArchiveCount = totalCount;
            bool hasMore = totalCount >= 0
                ? (pageNum * pageSize < totalCount)
                : (vlist != null && vlist.Count >= pageSize);
            page.Next = hasMore ? (pageNum + 1).ToString(CultureInfo.InvariantCulture) : "";
        }
    }
}
