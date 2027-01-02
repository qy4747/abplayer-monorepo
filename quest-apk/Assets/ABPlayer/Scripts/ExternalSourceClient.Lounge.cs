using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    internal sealed class IdjPluginAuthProfile
    {
        public string PluginId = "";
        public string PluginName = "";
        public bool Supported;
        public bool CanQr;
        public bool CanWebLogin;
        public string LoginUrl = "";
        public bool LoggedIn;
        public string UserId = "";
        public string Nickname = "";
        public string Avatar = "";
        public string Subtitle = "";
    }

    internal sealed class IdjPluginQrStart
    {
        public bool Ok;
        public string Error = "";
        public string SessionId = "";
        public string PluginId = "";
        public string PluginName = "";
        public string QrUrl = "";
        public string Hint = "";
        public int ExpiresInSec = 180;
        public int PollIntervalSec = 2;
    }

    internal sealed class IdjPluginQrPoll
    {
        public bool Ok;
        public string Error = "";
        public string Status = "";
        public string Message = "";
        public string Account = "";
        public string Subtitle = "";
        public IdjPluginAuthProfile Profile;
    }

    internal sealed partial class ExternalSourceClient
    {
        static string LoungeError(JObject body, string fallback)
        {
            string message = ExtractServerError(body, fallback);
            bool alreadyMentionsLogin = message.IndexOf("登录", StringComparison.Ordinal) >= 0;
            string advice = (string)body?["code"] switch
            {
                "need_login" => alreadyMentionsLogin ? "" : "请先登录账号",
                "cf_required" => "暂不支持站点验证",
                "need_proxy" => "请配置代理或换源",
                "rate_limit" or "timeout" or "upstream" => "请稍后重试",
                _ => (string)body?["action"] switch
                {
                    "login" => alreadyMentionsLogin ? "" : "请先登录账号", "retry" => "请稍后重试", "proxy" => "请配置代理", _ => ""
                }
            };
            return advice.Length == 0 || message == advice ? message : message + " · " + advice;
        }

        static IdjPluginAuthProfile ParseIdjPluginAuthProfile(JObject json, string fallbackPluginId)
        {
            if (json == null) return null;
            return new IdjPluginAuthProfile
            {
                PluginId = (string)json["pluginId"] ?? fallbackPluginId ?? "",
                PluginName = (string)json["pluginName"] ?? "",
                Supported = (bool?)json["supported"] == true,
                CanQr = (bool?)json["canQr"] == true,
                CanWebLogin = (bool?)json["canWebLogin"] == true,
                LoginUrl = (string)json["loginUrl"] ?? "",
                LoggedIn = (bool?)json["loggedIn"] == true,
                UserId = (string)json["userId"] ?? "",
                Nickname = (string)json["nickname"] ?? "",
                Avatar = (string)json["avatar"] ?? "",
                Subtitle = (string)json["subtitle"] ?? ""
            };
        }

        public IEnumerator FetchIdjPluginAuth(string pluginId, bool forceRefresh, Action<IdjPluginAuthProfile, string> done)
        {
            SyncVersion();
            if (string.IsNullOrWhiteSpace(pluginId))
            {
                done?.Invoke(null, "缺少插件 ID");
                yield break;
            }
            JObject json = null;
            string err = "";
            string path = LoungeRules.PluginAuthPath(pluginId, forceRefresh);
            yield return SendJson(UnityWebRequest.kHttpVerbGET, path, null, 10, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(null, err);
                yield break;
            }
            done?.Invoke(ParseIdjPluginAuthProfile(json, pluginId), "");
        }

        public IEnumerator StartIdjPluginQrLogin(string pluginId, Action<IdjPluginQrStart> done)
        {
            SyncVersion();
            JObject json = null;
            string err = "";
            string path = LoungeRules.PluginQrStartPath(pluginId);
            yield return SendJson(UnityWebRequest.kHttpVerbPOST, path, "{}", 14, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new IdjPluginQrStart { Ok = false, Error = err });
                yield break;
            }
            var res = new IdjPluginQrStart
            {
                Ok = true,
                SessionId = (string)json?["sessionId"] ?? "",
                PluginId = (string)json?["pluginId"] ?? pluginId ?? "",
                PluginName = (string)json?["pluginName"] ?? "",
                QrUrl = (string)json?["qrUrl"] ?? "",
                Hint = (string)json?["hint"] ?? "",
                ExpiresInSec = Math.Max(30, (int?)json?["expiresInSec"] ?? 180),
                PollIntervalSec = Mathf.Clamp((int?)json?["pollIntervalSec"] ?? 2, 2, 6)
            };
            if (string.IsNullOrEmpty(res.SessionId) || string.IsNullOrEmpty(res.QrUrl))
            {
                res.Ok = false;
                res.Error = "插件未返回有效的登录二维码";
            }
            done?.Invoke(res);
        }

        public IEnumerator PollIdjPluginQrLogin(string pluginId, string sessionId, Action<IdjPluginQrPoll> done)
        {
            SyncVersion();
            JObject json = null;
            string err = "";
            string path = LoungeRules.PluginQrPollPath(pluginId, sessionId);
            yield return SendJson(UnityWebRequest.kHttpVerbGET, path, null, 10, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new IdjPluginQrPoll { Ok = false, Error = err });
                yield break;
            }
            done?.Invoke(new IdjPluginQrPoll
            {
                Ok = true,
                Status = ((string)json?["status"] ?? "").Trim().ToLowerInvariant(),
                Message = (string)json?["message"] ?? "",
                Account = (string)json?["account"] ?? "",
                Subtitle = (string)json?["subtitle"] ?? "",
                Profile = ParseIdjPluginAuthProfile(json?["profile"] as JObject, pluginId)
            });
        }

        public IEnumerator LogoutIdjPlugin(string pluginId, Action<bool, string> done)
        {
            SyncVersion();
            string err = "";
            string path = LoungeRules.PluginLogoutPath(pluginId);
            yield return SendJson(UnityWebRequest.kHttpVerbPOST, path, "{}", 10, (_, _, e) => err = e);
            done?.Invoke(string.IsNullOrEmpty(err), err);
        }

        internal sealed class LoungeProvider : ILoungeComicSource, ILoungeMusicSource
        {
            readonly ExternalSourceClient client;
            readonly ExternalSourceEndpoint endpoint;
            readonly ExternalModeInfo mode;
            bool localProgressOnly;
            public string Key => endpoint.Id + "/" + mode.Id;
            public string Title => mode.DisplayName;
            internal string EndpointId => endpoint?.Id ?? "";
            internal string EndpointName => endpoint?.Name ?? "";
            internal string EndpointOrigin => endpoint?.Origin ?? "";
            internal string EndpointMediaOrigin => endpoint?.MediaOrigin ?? "";
            internal string ModeId => mode?.Id ?? "";
            internal bool CanSearch => mode.HasCapability("search");
            internal bool CanLogin => endpoint.HasAuthUi;
            internal bool Login() => client.store.LaunchLocalAuth(endpoint, mode.Id);
            bool Active => endpoint == client.store.ActiveEndpoint;
            internal LoungeProvider(ExternalSourceClient client, ExternalModeInfo mode)
            {
                this.client = client;
                this.mode = mode;
                endpoint = client.store.ActiveEndpoint;
            }

            internal LoungeFile Media(string raw, JObject headers = null)
            {
                if (!Active) return null;
                string url = ExternalSourceRules.ResolveMediaUrl(endpoint.Origin, endpoint.MediaOrigin, raw);
                if (!LoungeIO.HttpUrl(url)) return null;
                var file = new LoungeFile { Url = url };
                CopyHeaders(headers, file.Headers);
                // Credentials come exclusively from the scoped endpoint. Never trust credentials in a card.
                foreach (string key in new[] { "Cookie", "Cookie2", "Authorization", "Proxy-Authorization", "X-Access-Token" })
                    file.Headers.Remove(key);
                client.AttachEndpointAuth(endpoint, url, file.Headers);
                return file;
            }

            public IEnumerator Browse(LoungeQuery query, Action<LoungeListing, string> done)
            {
                if (!Active || !mode.Ready)
                {
                    done(null, mode.NeedsLogin ? "请打开插件登录" : "来源尚未就绪，请刷新");
                    yield break;
                }
                var listing = new LoungeListing();
                CatalogPage page = null;
                if (!string.IsNullOrWhiteSpace(query.Search))
                    yield return client.Search(mode.Id, query.Search, query.Cursor, p => page = p);
                else
                {
                    string error = "";
                    yield return client.FetchChannels(mode.Id, false, (tabs, err) => { listing.Channels = tabs; error = err; });
                    if (!string.IsNullOrEmpty(error)) { done(null, error); yield break; }
                    if (string.IsNullOrEmpty(query.Channel)) query.Channel = listing.Channels.FirstOrDefault()?.Id ?? "";
                    yield return client.FetchFeed(mode.Id, query.Channel, query.Cursor, query.Filters,
                        (p, filters) => { page = p; listing.Filters = filters; });
                }
                if (!Active || page == null) { done(null, "来源已变更，请刷新"); yield break; }
                if (!string.IsNullOrEmpty(page.Message)) { done(null, page.Message); yield break; }
                listing.Next = page.Next;
                foreach (var card in page.Items)
                {
                    var meta = client.GetMeta(card);
                    if (meta == null || meta.ModeId != mode.Id) continue;
                    listing.Items.Add(new LoungeItem
                    {
                        Source = this, Id = meta.ItemId, Title = card.Title, Artist = meta.Artist, Album = meta.Album,
                        Kind = !query.Music ? LoungeKind.Comic :
                            LoungeRules.IsTrack(meta.MediaKind, meta.TotalEpisodes) ? LoungeKind.Track : LoungeKind.Album,
                        Entitlement = meta.Entitlement, Cover = Media(card.Cover),
                        Seconds = (int)card.Duration, Extra = meta.ExtraJson
                    });
                }
                done(listing, "");
            }

            public IEnumerator Detail(LoungeItem item, Action<LoungeDetail, string> done)
            {
                if (!Active) { done(null, "请重新选择媒体源"); yield break; }
                ExternalDetailInfo detail = null;
                string error = "";
                yield return client.FetchDetail(mode.Id, item.Id, item.Extra, (d, e) => { detail = d; error = e; });
                if (detail == null) { done(null, error); yield break; }
                bool comic = item.Kind == LoungeKind.Comic;
                string resolvedWorkId = !string.IsNullOrWhiteSpace(detail.ItemId) ? detail.ItemId : (item.Id ?? "");
                string resolvedTitle = !string.IsNullOrWhiteSpace(detail.Title) ? detail.Title : item.Label;
                string resolvedAuthor = !string.IsNullOrWhiteSpace(detail.Author) ? detail.Author : (item.Artist ?? "");
                string resolvedCover = !string.IsNullOrWhiteSpace(detail.Cover) ? detail.Cover : (item.Cover?.Url ?? "");
                string resolvedExtra = !string.IsNullOrWhiteSpace(detail.ExtraJson) ? detail.ExtraJson : (item.Extra ?? "");
                var result = new LoungeDetail
                {
                    Title = detail.Title, Description = detail.Description, ResumeRoute = detail.ResumeRouteId,
                    ResumeChapter = detail.ResumeEpisodeIndex, ResumePage = detail.ResumePageIndex,
                    ItemId = resolvedWorkId, Author = resolvedAuthor, CoverUrl = resolvedCover, ExtraJson = resolvedExtra
                };
                ComicFavoriteEntry workFavorite = comic
                    ? ComicFavoriteRules.CreateOnlineEntry(
                        EndpointId,
                        EndpointName,
                        EndpointOrigin,
                        EndpointMediaOrigin,
                        ModeId,
                        !string.IsNullOrWhiteSpace(item.SourceLabel) ? item.SourceLabel : Title,
                        resolvedWorkId,
                        resolvedTitle,
                        resolvedAuthor,
                        resolvedCover,
                        resolvedExtra)
                    : null;
                foreach (var route in detail.Routes)
                {
                    var items = new List<LoungeItem>();
                    foreach (var episode in route.Episodes.OrderBy(e => e.Index))
                    {
                        if (episode.Index < 0 || string.IsNullOrWhiteSpace(episode.Id)) continue;
                        var extra = string.IsNullOrEmpty(episode.ExtraJson) ? null : JObject.Parse(episode.ExtraJson);
                        items.Add(new LoungeItem
                        {
                            Source = this, Kind = comic ? LoungeKind.Chapter : LoungeKind.Track,
                            Id = comic ? resolvedWorkId : item.Id, Route = route.Id, Episode = episode.Id, Index = episode.Index,
                            Title = episode.Title, Artist = (string)extra?["artist"] ?? detail.Author,
                            Album = (string)extra?["album"] ?? item.Title, Entitlement = (string)extra?["entitlement"],
                            Seconds = episode.DurationSec, Cover = Media((string)extra?["cover"] ?? detail.Cover) ?? item.Cover,
                            Extra = episode.ExtraJson, ReadingMode = detail.ReadingMode, Direction = detail.ReadingDirection,
                            CardExtra = detail.ExtraJson ?? item.Extra, SourceLabel = item.SourceLabel,
                            FavoriteTemplate = workFavorite
                        });
                    }
                    if (items.Count > 0) result.Routes.Add((route.Id, route.Name, items));
                    if (!comic) break;
                }
                if (result.Routes.Count == 0) done(null, comic ? "没有可读章节" : "没有可播放曲目");
                else done(result, "");
            }

            public IEnumerator Open(LoungeItem chapter, Action<LoungeChapter, string> done)
            {
                if (!Active) { done(null, "请重新选择漫画源"); yield break; }
                string path = LoungeRules.PagesPath(mode.Id, chapter.Id, chapter.Episode, chapter.Index,
                    chapter.Route, chapter.Extra, chapter.CardExtra);
                JObject data = null;
                string error = "";
                yield return client.SendJson("GET", path, null, 18, (j, _, e) => { data = j; error = e; });
                if (!string.IsNullOrEmpty(error)) { done(null, error); yield break; }
                if (data?["pages"] is not JArray pages || pages.Count == 0 ||
                    (data["chapterId"] != null && (string)data["chapterId"] != chapter.Episode) ||
                    (data["itemId"] != null && (string)data["itemId"] != chapter.Id))
                { done(null, "来源返回的章节为空或不匹配"); yield break; }
                var result = new LoungeChapter
                {
                    Mode = (string)data["readingMode"] ?? chapter.ReadingMode,
                    Direction = (string)data["readingDirection"] ?? chapter.Direction
                };
                foreach (var row in pages)
                {
                    if (row is not JObject page || (int?)page["index"] != result.Pages.Count)
                    { done(null, "章节页序不完整"); yield break; }
                    var file = Media((string)page["url"], data["headers"] as JObject);
                    if (file == null) { done(null, "章节图片地址无效"); yield break; }
                    file.Width = (int?)page["width"] ?? 0;
                    file.Height = (int?)page["height"] ?? 0;
                    result.Pages.Add(file);
                }
                done(result, "");
            }

            public IEnumerator Save(LoungeItem chapter, int page, float ratio, bool finished)
            {
                if (localProgressOnly || !Active) yield break;
                var body = new JObject
                {
                    ["id"] = chapter.Id, ["chapterId"] = chapter.Episode, ["chapterIndex"] = chapter.Index,
                    ["pageIndex"] = page, ["scrollRatio"] = ratio, ["finished"] = finished
                };
                yield return client.SendJson("POST", "/api/v1/modes/" + Uri.EscapeDataString(mode.Id) + "/comic/progress",
                    body.ToString(Formatting.None), 6, (_, status, _) => { if (status is 404 or 501) localProgressOnly = true; });
            }

            internal static JObject PlayBody(string modeId, LoungeItem track, string quality)
            {
                var body = new JObject { ["source"] = modeId, ["id"] = track.Id, ["episodeIndex"] = track.Index };
                if (!string.IsNullOrEmpty(track.Episode))
                {
                    body["routeId"] = track.Route;
                    body["episodeId"] = track.Episode;
                }
                if (!string.IsNullOrEmpty(track.Extra)) body["extra"] = JObject.Parse(track.Extra);
                if (!string.IsNullOrEmpty(quality)) body["quality"] = quality;
                return body;
            }

            public IEnumerator Play(LoungeItem track, string quality, Action<LoungeSong, string> done)
            {
                if (!Active) { done(null, "请重新选择音乐源"); yield break; }
                JObject data = null;
                string error = "";
                yield return client.SendJson("POST", "/api/v1/play", PlayBody(mode.Id, track, quality).ToString(Formatting.None),
                    18, (j, _, e) => { data = j; error = e; });
                if (!string.IsNullOrEmpty(error)) { done(null, error); yield break; }
                var audio = Media((string)data?["audioUrl"], data?["headers"] as JObject);
                string type = (string)data?["streamType"];
                if (audio == null || Media((string)data["streamUrl"]) == null ||
                    ((bool?)data["audioOnly"] != true && (string)data["mediaKind"] != "audio") ||
                    type is not ("progressive" or "hls"))
                { done(null, "来源未返回有效的纯音频流"); yield break; }
                var lyrics = data["lyrics"] as JObject;
                var song = new LoungeSong
                {
                    Audio = audio, Cover = Media((string)data["cover"]) ?? track.Cover,
                    Mime = ExternalSourceRules.MimeTypeForStreamType(type),
                    Title = (string)data["title"] ?? track.Title, Artist = (string)data["author"] ?? track.Artist,
                    Album = (string)data["album"] ?? track.Album, Entitlement = (string)data["entitlement"] ?? track.Entitlement,
                    Seconds = (int?)data["durationSec"] ?? track.Seconds, Quality = quality,
                    Inline = ParseLyrics(lyrics), LyricsUrl = (string)lyrics?["url"]
                };
                if (data["qualities"] is JArray options)
                    foreach (var q in options.OfType<JObject>())
                    {
                        string id = (string)q["id"];
                        if (string.IsNullOrEmpty(id)) continue;
                        song.Qualities.Add((id, (string)q["label"] ?? id));
                        if ((bool?)q["active"] == true) song.Quality = id;
                    }
                done(song, "");
            }

            internal static LoungeLyrics ParseLyrics(JObject lyrics)
            {
                if (lyrics == null) return null;
                var result = new LoungeLyrics();
                if ((string)lyrics["format"] == "none") return result;
                if (lyrics["lines"] is JArray lines)
                    foreach (var line in lines.OfType<JObject>())
                        if (line["timeMs"]?.Type == JTokenType.Integer && line["text"]?.Type == JTokenType.String)
                            result.Lines.Add(((long)line["timeMs"], (string)line["text"], (string)line["trans"] ?? ""));
                ParseChorusHints(lyrics["chorus"] ?? lyrics["choruses"] ?? lyrics["climax"], result.ChorusHints);
                if (result.Lines.Count > 0)
                {
                    result.Lines.Sort((a,b) => a.ms.CompareTo(b.ms));
                    return result;
                }
                string lrc = (string)lyrics["lrc"];
                if (string.IsNullOrWhiteSpace(lrc)) return result.ChorusHints.Count > 0 ? result : null;
                var parsed = LoungeLyrics.Parse(lrc, (string)lyrics["tlyric"], (string)lyrics["format"] == "plain");
                if (result.ChorusHints.Count > 0)
                {
                    parsed.ChorusHints.AddRange(result.ChorusHints);
                    parsed.ChorusHints.Sort((a, b) => a.start.CompareTo(b.start));
                }
                return parsed;
            }

            static void ParseChorusHints(JToken token, List<(long start, long end)> dst)
            {
                if (token == null || dst == null) return;
                void AddObj(JObject obj)
                {
                    if (obj == null) return;
                    long? s = (long?)obj["startMs"] ?? (long?)obj["startTime"] ?? (long?)obj["start"];
                    long? e = (long?)obj["endMs"] ?? (long?)obj["endTime"] ?? (long?)obj["end"];
                    if (!s.HasValue || !e.HasValue) return;
                    long startMs = s.Value, endMs = e.Value;
                    // Support both milliseconds and seconds if a provider returns small second values.
                    if (endMs > 0 && endMs < 1000 && startMs < 1000) { startMs *= 1000L; endMs *= 1000L; }
                    if (endMs > startMs + 2000L) dst.Add((Math.Max(0L, startMs), endMs));
                }
                if (token is JArray arr)
                    foreach (var el in arr.OfType<JObject>()) AddObj(el);
                else if (token is JObject single)
                    AddObj(single);
                dst.Sort((a, b) => a.start.CompareTo(b.start));
            }

            public IEnumerator Lyrics(LoungeItem track, LoungeSong song, Action<LoungeLyrics> done)
            {
                if (song.Inline != null || !Active) { done(song.Inline); yield break; }
                string path = song.LyricsUrl;
                if (string.IsNullOrWhiteSpace(path))
                {
                    string E(string s) => Uri.EscapeDataString(s ?? "");
                    path = "/api/v1/modes/" + E(mode.Id) + "/lyrics?id=" + E(track.Episode ?? track.Id)
                        + "&title=" + E(song.Title) + "&artist=" + E(song.Artist);
                    if (!string.IsNullOrEmpty(track.Extra)) path += "&extra=" + E(track.Extra);
                }
                var file = Media(path);
                if (file == null) { done(null); yield break; }
                if (ExternalSourceRules.IsSameOrigin(endpoint.Origin, file.Url))
                {
                    yield return client.SendJson("GET", new Uri(file.Url).PathAndQuery, null, 10,
                        (obj, _, error) => done(string.IsNullOrEmpty(error) ? ParseLyrics(obj) : null));
                }
                else
                    yield return LoungeIO.Run(() => ParseLyrics(JObject.Parse(System.Text.Encoding.UTF8.GetString(
                        LoungeIO.Bytes(file, false)))), (value, _) => done(value));
            }
        }
    }
}
