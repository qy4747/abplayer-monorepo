using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    public sealed partial class BilibiliClient
    {
        const string LiveSite = "https://live.bilibili.com/";
        string LiveApi => IsPreviewMode ? ResolvePreviewOrigin() : "https://api.live.bilibili.com";
        internal readonly List<string> LiveAreas = new();
        readonly Dictionary<string, (int parentAreaId, int areaId)> liveAreaIds = new(StringComparer.Ordinal);

        internal static long LiveRoomId(string input, bool allowNumber = false)
        {
            string text = (input ?? "").Trim();
            if (text.Length == 0) return 0;
            if (allowNumber && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                return number;
            if (text.IndexOf("live.bilibili.com/", StringComparison.OrdinalIgnoreCase) < 0) return 0;
            text = ExtractUrlOrSelf(text);
            if (text.StartsWith("live.bilibili.com/", StringComparison.OrdinalIgnoreCase)) text = "https://" + text;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http") ||
                uri.Host != "live.bilibili.com" || !uri.IsDefaultPort || uri.UserInfo.Length > 0) return 0;
            var path = uri.AbsolutePath.Trim('/').Split('/');
            string id = path.Length == 1 ? path[0] : path.Length == 2 && (path[0] == "blanc" || path[0] == "h5") ? path[1] : "";
            return long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out number) ? number : 0;
        }

        static bool TryReadLiveInt(JToken token, out long value)
        {
            value = 0;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return false;
            if (TryReadLong(token, out value)) return true;
            if (token.Type == JTokenType.String &&
                long.TryParse(((string)token ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return true;
            return false;
        }

        static long LiveNumber(JToken token) => TryReadLiveInt(token, out long n) ? n : 0;
        static bool IsLiveApiOk(JObject json) => json != null && TryReadLiveInt(json["code"], out long code) && code == 0;
        static string LiveText(JObject data, params string[] keys)
        {
            foreach (var key in keys)
            {
                string value = TryReadString(data?[key]).Trim();
                if (value.Length != 0) return value.Replace("<", "＜").Replace(">", "＞");
            }
            return "";
        }

        static string LiveError(JObject json, string fallback) =>
            TryReadLiveInt(json?["code"], out long code)
                ? code switch
                {
                    -101 => "请先在设置中登录 B站",
                    -352 or -412 => "B站直播暂时限制了此请求，请稍后重试",
                    -400 or -404 or 60004 => "未找到直播间，请检查房间号",
                    _ => fallback
                }
                : fallback;

        static string RoomUnavailable(JObject data)
        {
            if (data == null) return "直播间信息获取失败";
            if ((TryReadBool(data["is_locked"], out bool locked) && locked) ||
                (TryReadBool(data["encrypted"], out bool encrypted) && encrypted))
                return "此直播间限制观看，请在 B站确认观看权限";
            return LiveNumber(data["live_status"]) switch { 1 => "", 2 => "该直播间正在轮播", _ => "主播暂未开播" };
        }

        static CatalogMedia LiveCard(JObject row)
        {
            long id = LiveNumber(row["room_id"]);
            if (id <= 0) id = LiveNumber(row["roomid"]);
            if (id <= 0 || LiveNumber(row["is_ad"]) != 0 ||
                (TryReadLiveInt(row["live_status"], out long liveStatus) && liveStatus != 1)) return null;
            string author = LiveText(row, "uname", "username");
            string title = LiveText(row, "title", "room_title");
            BilibiliMediaStats liveStats = null;
            if (row["watched_show"] is JObject watched && (!TryReadBool(watched["switch"], out bool showWatched) || showWatched))
            {
                string small = TryReadString(watched["text_small"]).Trim();
                long num = LiveNumber(watched["num"]);
                if (num > 0 || (small.Length > 0 && small != "0" && small != "--"))
                {
                    liveStats = new BilibiliMediaStats
                    {
                        IsLive = true,
                        IsLiveWatched = true,
                        Views = num > 0 ? num : -1L,
                        ViewsText = small
                    };
                }
            }
            if (liveStats == null)
            {
                long online = LiveNumber(row["online"]);
                if (online > 0)
                    liveStats = new BilibiliMediaStats { IsLive = true, IsLiveWatched = false, Views = online };
            }
            return new CatalogMedia
            {
                Source = "bilibili", Uri = LiveSite + id, Title = title.Length > 0 ? title : $"直播间 {id}",
                Author = author.Length > 0 ? author : $"直播间 {id}",
                AuthorMid = LiveNumber(row["uid"] ?? row["mid"]), Avatar = NormalizeImageUrl(LiveText(row, "face")),
                Cover = NormalizeImageUrl(LiveText(row, "cover", "user_cover", "system_cover", "cover_from_user", "room_cover", "keyframe")),
                BilibiliStats = liveStats,
                Layout = "mono", Projection = "flat"
            };
        }

        IEnumerator BrowseLiveRoom(long id, CatalogPage page)
        {
            JObject json = null;
            yield return SendJsonGet(LiveApi + "/room/v1/Room/get_info?id=" + id, (j, _, __, ___) => json = j,
                refererOverride: LiveSite + id);
            if (json?["data"] is not JObject room || !IsLiveApiOk(json))
            {
                page.Message = LiveError(json, "无法获取直播间信息，请检查房间号");
                yield break;
            }
            page.Message = RoomUnavailable(room);
            if (page.Message.Length == 0 && LiveCard(room) is CatalogMedia card) page.Items.Add(card);
        }

        const int MaxLiveRecPages = 20;
        const int MaxLiveAreaPages = 50;
        const int LiveAreaPageSize = 30;
        const int MaxLiveFollowingPages = 20;
        const int LiveFollowingPageSize = 29;

        IEnumerator FetchLiveAreaPage(
            int parentAreaId, int areaId, int areaPage, bool isAppend, int version, int auth,
            CatalogBrowseState state, CatalogPage page, Action<bool> done)
        {
            JObject areaJson = null;
            long areaHttp = 0;
            string url = LiveApi +
                $"/room/v3/area/getRoomList?platform=web&parent_area_id={parentAreaId}&area_id={areaId}&page={areaPage}&page_size={LiveAreaPageSize}&sort_type=online";
            yield return SendJsonGet(url, (j, c, _, __) => { areaJson = j; areaHttp = c; }, refererOverride: LiveSite);
            if (version != state.Version || auth != AuthVersion)
            {
                done?.Invoke(false);
                yield break;
            }
            if (areaJson?["data"] is not JObject areaData || !IsLiveApiOk(areaJson))
            {
                if (isAppend)
                {
                    if (areaHttp == 404) page.Next = "";
                    else page.Message = LiveError(areaJson, "未能加载更多直播，请稍后重试");
                }
                done?.Invoke(false);
                yield break;
            }
            if (areaData["list"] is not JArray areaList)
            {
                if (isAppend)
                    page.Message = "未能加载更多直播，请稍后重试";
                done?.Invoke(false);
                yield break;
            }
            var seen = new HashSet<string>();
            int rawRows = 0;
            foreach (var row in areaList.OfType<JObject>())
            {
                rawRows++;
                var card = LiveCard(row);
                if (card == null || !seen.Add(card.Uri)) continue;
                page.Items.Add(card);
            }
            long totalCount = LiveNumber(areaData["count"]);
            page.Next = CatalogPaginationRules.HasMoreLiveAreaPages(areaPage, rawRows, totalCount, LiveAreaPageSize, MaxLiveAreaPages)
                ? "area:" + (areaPage + 1).ToString(CultureInfo.InvariantCulture)
                : "";
            if (!isAppend && page.Items.Count == 0 && string.IsNullOrEmpty(page.Next))
                page.Message = "该分区暂无直播，可切换至热门直播";
            done?.Invoke(true);
        }

        IEnumerator BrowseLive(CatalogBrowseState state, string query, string rawCursor, CatalogPage page)
        {
            string section = state.LiveSection;
            bool following = section == "following";
            int version = state.Version, auth = AuthVersion;
            if (following && !LoggedIn && !HasAuthCookie(cookies))
            {
                page.Message = "登录 B站后可查看关注的主播";
                yield break;
            }
            string cursor = (rawCursor ?? "").Trim();
            bool hasAreaCursor = CatalogPaginationRules.TryParseLiveAreaCursor(cursor, out int requestedAreaPage);
            int pageNum = int.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPage) && parsedPage > 0
                ? parsedPage
                : 1;
            bool isAppend = hasAreaCursor || pageNum > 1;
            if (isAppend)
            {
                if (query.Length > 0)
                {
                    page.Next = "";
                    yield break;
                }
                if (following)
                {
                    if (hasAreaCursor || pageNum > MaxLiveFollowingPages)
                    {
                        page.Next = "";
                        yield break;
                    }
                    int followingPage = pageNum - 1;
                    JObject fJson = null;
                    long fHttp = 0;
                    string fUrl = LiveApi +
                        $"/xlive/web-ucenter/user/following?page={followingPage}&page_size={LiveFollowingPageSize}&ignoreRecord=1&hit_ab=true";
                    yield return SendJsonGet(fUrl, (j, c, _, __) => { fJson = j; fHttp = c; }, refererOverride: LiveSite);
                    if (version != state.Version || auth != AuthVersion) yield break;
                    if (fJson?["data"] is not JObject fData || !IsLiveApiOk(fJson))
                    {
                        if (fHttp == 404) page.Next = "";
                        else page.Message = LiveError(fJson, "未能加载更多关注直播，请稍后重试");
                        yield break;
                    }
                    if (fData["list"] is not JArray fList)
                    {
                        page.Message = "未能加载更多关注直播，请稍后重试";
                        yield break;
                    }
                    var fSeen = new HashSet<string>();
                    int fRawRows = 0;
                    bool sawOffline = false;
                    foreach (var row in fList.OfType<JObject>())
                    {
                        if (TryReadLiveInt(row["live_status"], out long liveStatus) && liveStatus != 1)
                        {
                            sawOffline = true;
                            continue;
                        }
                        fRawRows++;
                        var card = LiveCard(row);
                        if (card == null || !fSeen.Add(card.Uri)) continue;
                        page.Items.Add(card);
                    }
                    long liveCount = LiveNumber(fData["live_count"]);
                    long totalPage = LiveNumber(fData["totalPage"]);
                    page.Next = CatalogPaginationRules.HasMoreLiveFollowingPages(
                        pageNum, page.Items.Count, fRawRows, sawOffline, liveCount, totalPage, LiveFollowingPageSize, MaxLiveFollowingPages)
                        ? (pageNum + 1).ToString(CultureInfo.InvariantCulture)
                        : "";
                    yield break;
                }
                if (section.Length > 0)
                {
                    int areaPage = hasAreaCursor ? requestedAreaPage : pageNum;
                    if (areaPage > MaxLiveAreaPages || !liveAreaIds.TryGetValue(section, out var area))
                    {
                        page.Next = "";
                        yield break;
                    }
                    yield return FetchLiveAreaPage(area.parentAreaId, area.areaId, areaPage, isAppend: true, version, auth, state, page, null);
                    yield break;
                }
                if (hasAreaCursor || pageNum > MaxLiveRecPages)
                {
                    page.Next = "";
                    yield break;
                }
                JObject moreJson = null;
                long moreHttp = 0;
                yield return SendJsonGet(LiveApi + "/xlive/web-interface/v1/webMain/getMoreRecList?platform=web",
                    (j, c, _, __) => { moreJson = j; moreHttp = c; }, refererOverride: LiveSite);
                if (version != state.Version || auth != AuthVersion) yield break;
                if (moreJson?["data"] is not JObject moreData || !IsLiveApiOk(moreJson))
                {
                    if (moreHttp == 404) page.Next = "";
                    else page.Message = LiveError(moreJson, "未能加载更多直播，请稍后重试");
                    yield break;
                }
                if (moreData["recommend_room_list"] is not JArray moreList)
                {
                    page.Message = "未能加载更多直播，请稍后重试";
                    yield break;
                }
                var moreSeen = new HashSet<string>();
                foreach (var row in moreList.OfType<JObject>())
                {
                    var card = LiveCard(row);
                    if (card == null || !moreSeen.Add(card.Uri)) continue;
                    page.Items.Add(card);
                }
                page.Next = (page.Items.Count > 0 && pageNum < MaxLiveRecPages)
                    ? (pageNum + 1).ToString(CultureInfo.InvariantCulture)
                    : "";
                yield break;
            }
            if (!following && section.Length > 0 && query.Length == 0 && liveAreaIds.TryGetValue(section, out var knownArea))
            {
                bool areaOk = false;
                yield return FetchLiveAreaPage(knownArea.parentAreaId, knownArea.areaId, 1, isAppend: false, version, auth, state, page, ok => areaOk = ok);
                if (version != state.Version || auth != AuthVersion || areaOk) yield break;
            }
            JObject json = null;
            string path = following ? "/xlive/web-ucenter/v1/xfetter/GetWebList?page=1&page_size=20&hit_ab=true"
                                    : "/xlive/web-interface/v1/index/getList?platform=web";
            yield return SendJsonGet(LiveApi + path, (j, _, __, ___) => json = j, refererOverride: LiveSite);
            if (version != state.Version || auth != AuthVersion) yield break;
            if (json?["data"] is not JObject data || !IsLiveApiOk(json))
            {
                page.Message = LiveError(json, "未能获取直播列表，可直接输入房间号");
                yield break;
            }

            var seen = new HashSet<string>();
            int followingRawLiveRows = 0;
            bool sawFollowingOffline = false;
            void Add(JToken token)
            {
                if (token is not JArray list) return;
                foreach (var row in list.OfType<JObject>())
                {
                    if (following)
                    {
                        if (TryReadLiveInt(row["live_status"], out long liveStatus) && liveStatus != 1)
                        {
                            sawFollowingOffline = true;
                            continue;
                        }
                        followingRawLiveRows++;
                    }
                    var card = LiveCard(row);
                    if (card == null || !seen.Add(card.Uri)) continue;
                    if (query.Length == 0 || card.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        card.Author.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        page.Items.Add(card);
                }
            }
            if (following)
            {
                Add(data["rooms"]);
                Add(data["list"]);
            }
            else
            {
                LiveAreas.Clear();
                liveAreaIds.Clear();
                if (section == "") Add(data["recommend_room_list"]);
                if (data["room_list"] is JArray groups)
                {
                    foreach (var group in groups.OfType<JObject>())
                    {
                        var info = group["module_info"] as JObject;
                        string title = LiveText(info, "title");
                        if (title.Length > 0 && title != "推荐直播")
                        {
                            if (!LiveAreas.Contains(title)) LiveAreas.Add(title);
                            if (CatalogPaginationRules.TryParseLiveAreaLink(TryReadString(info?["link"]), out int parentId, out int subAreaId))
                            {
                                liveAreaIds[title] = (parentId, subAreaId);
                            }
                            else if (TryReadInt(info?["parent_area_id"], out int directParent) && directParent > 0)
                            {
                                int directSub = TryReadInt(info?["area_id"], out int sub) && sub >= 0 ? sub : 0;
                                liveAreaIds[title] = (directParent, directSub);
                            }
                        }
                        if (section == "" || section == title) Add(group["list"]);
                    }
                }
            }
            if (query.Length == 0)
            {
                if (following)
                {
                    long liveCount = Math.Max(LiveNumber(data["live_count"]), LiveNumber(data["count"]));
                    if (CatalogPaginationRules.HasMoreLiveFollowingPages(
                        1, page.Items.Count, followingRawLiveRows, sawFollowingOffline, liveCount, 0, LiveFollowingPageSize, MaxLiveFollowingPages))
                        page.Next = "2";
                }
                else if (section.Length == 0 && page.Items.Count >= 6)
                {
                    page.Next = "2";
                }
                else if (section.Length > 0 && liveAreaIds.ContainsKey(section))
                {
                    // Fallback preview from index/getList only has <=10 rooms; resume from getRoomList page 1
                    // so rooms 11-30 are never skipped (CatalogHomeView deduplicates overlap via CanonicalKey).
                    page.Next = "area:1";
                }
            }
            if (page.Items.Count == 0 && string.IsNullOrEmpty(page.Next))
                page.Message = query.Length > 0 ? "当前列表未找到匹配的主播或标题，也可以输入房间号" :
                    following ? "关注的主播暂未开播" : "该分区暂无直播，可切换至热门直播";
        }

        internal IEnumerator OpenLiveChat(long roomId, Action<Uri, string> ready)
        {
            int auth = AuthVersion;
            JObject reply = null;
            var args = new Dictionary<string, string> { ["id"] = roomId.ToString(CultureInfo.InvariantCulture),
                ["type"] = "0", ["web_location"] = "444.8" };
            yield return GetWbiJson("/xlive/web-room/v1/index/getDanmuInfo", null, args, (j, _) => reply = j,
                refererOverride: LiveSite + roomId, live: true);
            if (auth != AuthVersion || !IsLiveApiOk(reply) || reply["data"] is not JObject data ||
                data["host_list"] is not JArray hosts) yield break;
            string token = TryReadString(data["token"]);
            if (string.IsNullOrEmpty(token)) yield break;
            foreach (var node in hosts.OfType<JObject>())
            {
                string host = TryReadString(node["host"]);
                if (!TryReadInt(node["wss_port"], out int port)) continue;
                Uri endpoint;
#if UNITY_EDITOR
                if (IsPreviewMode && new Uri(LiveApi).IsLoopback && host == new Uri(LiveApi).Host && port == new Uri(LiveApi).Port)
                    endpoint = new UriBuilder("ws", host, port, "/sub").Uri;
                else
#endif
                {
                    if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.EndsWith(".chat.bilibili.com", StringComparison.OrdinalIgnoreCase)
                        || (port != 443 && port != 2245)) continue;
                    endpoint = new UriBuilder("wss", host, port, "/sub").Uri;
                }
                var body = new JObject
                {
                    ["uid"] = LoggedIn ? Mid : 0, ["roomid"] = roomId, ["protover"] = 2, ["platform"] = "web",
                    ["type"] = 2, ["key"] = token, ["buvid"] = GetCookieValue(cookies, "buvid3") ?? ""
                };
                ready(endpoint, body.ToString(Newtonsoft.Json.Formatting.None));
                yield break;
            }
        }

        static int LiveQn(string key) => key != null && key.StartsWith("live-", StringComparison.Ordinal) &&
            int.TryParse(key.Substring(5), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;

        IEnumerator ResolveLive(CatalogMedia media, long id, string preference, Action<PlaybackSourceDescriptor> done)
        {
            int auth = AuthVersion;
            void Fail(string reason, bool unavailable = false) => done?.Invoke(new PlaybackSourceDescriptor
                { Source = "bilibili", AuthVersion = auth, Error = reason, LiveUnavailable = unavailable });
            JObject json = null;
            yield return SendJsonGet(LiveApi + "/room/v1/Room/room_init?id=" + id, (j, _, __, ___) => json = j,
                refererOverride: LiveSite + id);
            if (json?["data"] is not JObject room || !IsLiveApiOk(json))
            {
                Fail(LiveError(json, "无法获取直播间状态"));
                yield break;
            }
            string error = RoomUnavailable(room);
            if (error != "") { Fail(error, true); yield break; }
            long roomId = LiveNumber(room["room_id"]);
            if (roomId <= 0 || auth != AuthVersion) { Fail("直播间或登录状态已变更"); yield break; }
            int requested = LiveQn(preference);
            string url = LiveApi + "/xlive/web-room/v2/index/getRoomPlayInfo?room_id=" + roomId +
                "&protocol=0,1&format=0,1,2&codec=0,1&platform=web&ptype=8&qn=" + requested;
            yield return SendJsonGet(url, (j, _, __, ___) => json = j, refererOverride: LiveSite + roomId);
            if (json?["data"] is not JObject data || !IsLiveApiOk(json) || auth != AuthVersion)
            {
                Fail(LiveError(json, "未能取得直播流，请稍后重试"));
                yield break;
            }
            if (data["live_status"] != null && LiveNumber(data["live_status"]) != 1) { Fail("主播已下播", true); yield break; }
            var play = (data["playurl_info"] as JObject)?["playurl"] as JObject;
            var desc = LiveDescriptor(play, media, roomId, requested);
            if (desc == null) { Fail("该直播间未提供可播放的公开线路，请检查登录和观看权限"); yield break; }
            desc.AuthVersion = auth;
            done?.Invoke(desc);
        }

        PlaybackSourceDescriptor LiveDescriptor(JObject play, CatalogMedia card, long roomId, int requested)
        {
            if (play?["stream"] is not JArray streams) return null;
            var labels = new Dictionary<int, string>();
            if (play["g_qn_desc"] is JArray names)
                foreach (var name in names.OfType<JObject>())
                    if (TryReadInt(name["qn"], out int q) && q > 0) labels[q] = LiveText(name, "desc");
            // Keep mirrors from one rendition only. Prefer a matching HLS stream and a widely supported codec.
            var choices = new List<(int rank, int qn, JObject codec, string mime, List<string> urls)>();
            foreach (var stream in streams.OfType<JObject>())
            {
                if (stream["format"] is not JArray formats) continue;
                foreach (var format in formats.OfType<JObject>())
                {
                    if (format["codec"] is not JArray codecs) continue;
                    string kind = LiveText(format, "format_name");
                    bool hls = LiveText(stream, "protocol_name") == "http_hls" && (kind == "ts" || kind == "fmp4");
                    if (!hls && (kind != "flv" || LiveText(stream, "protocol_name") != "http_stream")) continue;
                    foreach (var codec in codecs.OfType<JObject>())
                    {
                        string encoding = LiveText(codec, "codec_name");
                        if (encoding != "avc" && !(hls && encoding == "hevc")) continue;
                        if (!TryReadInt(codec["current_qn"], out int qn) || qn <= 0 || codec["url_info"] is not JArray mirrors) continue;
                        var urls = new List<string>();
                        foreach (var mirror in mirrors.OfType<JObject>())
                        {
                            string mediaUrl = TryReadString(mirror["host"]) + TryReadString(codec["base_url"]) + TryReadString(mirror["extra"]);
                            if (IsAllowedMediaUrl(mediaUrl) && (mediaUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || IsPreviewMode)
                                && !urls.Contains(mediaUrl)) urls.Add(mediaUrl);
                        }
                        if (urls.Count == 0) continue;
                        int rank = (requested > 0 && requested != qn ? 10 : 0) + (!hls ? 5 : 0) +
                            (encoding == "hevc" ? 2 : 0) + (kind == "fmp4" ? 1 : 0);
                        choices.Add((rank, qn, codec, hls ? "application/vnd.apple.mpegurl" : "video/x-flv", urls));
                    }
                }
            }
            if (choices.Count == 0) return null;
            var pick = choices.OrderBy(item => item.rank).First();
            var headers = new Dictionary<string, string> { ["Referer"] = LiveSite + roomId, ["User-Agent"] = DefaultUserAgent };
            var result = PlaybackSourceDescriptor.FromSingleUrl("bili-live:" + roomId, "bilibili", pick.urls[0], headers,
                seekable: false, bypassCache: true, mimeType: pick.mime);
            for (int i = 1; i < pick.urls.Count; i++) result.VideoTrack.Urls.Add(pick.urls[i]);
            result.BilibiliLiveRoomId = roomId;
            result.LivePreference = requested > 0 ? "live-" + requested : "auto";
            result.ActiveQuality = "live-" + pick.qn;
            result.Title = card.Title;
            result.Author = card.Author;
            result.AuthorMid = card.AuthorMid;
            result.CoverUrl = card.Cover;
            result.ViewType = "flat";
            result.StereoMode = "mono";
            result.AllowPcRtx3D = false;
            var offered = new HashSet<int> { pick.qn };
            foreach (var choice in choices)
                if (choice.codec["accept_qn"] is JArray qns)
                    foreach (var value in qns)
                        if (TryReadInt(value, out int n) && n > 0) offered.Add(n);
            foreach (int n in offered.OrderByDescending(n => n))
            {
                if (!labels.TryGetValue(n, out string label) || string.IsNullOrEmpty(label)) label = "档位 " + n;
                result.Qualities.Add(new PlaybackQualityOption { Key = "live-" + n, Label = label, Qn = n, Available = true });
            }
            return result;
        }
    }
}
