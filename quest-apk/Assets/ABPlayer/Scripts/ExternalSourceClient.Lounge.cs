using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    internal sealed partial class ExternalSourceClient
    {
        static string LoungeError(JObject body, string fallback)
        {
            string message = ExtractServerError(body, fallback);
            string advice = (string)body?["code"] switch
            {
                "need_login" => "请打开插件登录",
                "cf_required" => "暂不支持站点验证",
                "need_proxy" => "请配置代理或换源",
                "rate_limit" or "timeout" or "upstream" => "请稍后重试",
                _ => (string)body?["action"] switch
                {
                    "login" => "请打开插件登录", "retry" => "请稍后重试", "proxy" => "请配置代理", _ => ""
                }
            };
            return advice.Length == 0 || message == advice ? message : message + " · " + advice;
        }

        internal sealed class LoungeProvider : ILoungeComicSource, ILoungeMusicSource
        {
            readonly ExternalSourceClient client;
            readonly ExternalSourceEndpoint endpoint;
            readonly ExternalModeInfo mode;
            bool localProgressOnly;
            public string Key => endpoint.Id + "/" + mode.Id;
            public string Title => mode.DisplayName;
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
                var result = new LoungeDetail
                {
                    Title = detail.Title, Description = detail.Description, ResumeRoute = detail.ResumeRouteId,
                    ResumeChapter = detail.ResumeEpisodeIndex, ResumePage = detail.ResumePageIndex
                };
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
                            Id = comic ? detail.ItemId : item.Id, Route = route.Id, Episode = episode.Id, Index = episode.Index,
                            Title = episode.Title, Artist = (string)extra?["artist"] ?? detail.Author,
                            Album = (string)extra?["album"] ?? item.Title, Entitlement = (string)extra?["entitlement"],
                            Seconds = episode.DurationSec, Cover = Media((string)extra?["cover"] ?? detail.Cover) ?? item.Cover,
                            Extra = episode.ExtraJson, ReadingMode = detail.ReadingMode, Direction = detail.ReadingDirection,
                            CardExtra = detail.ExtraJson ?? item.Extra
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
                if (result.Lines.Count > 0)
                {
                    result.Lines.Sort((a,b) => a.ms.CompareTo(b.ms));
                    return result;
                }
                string lrc = (string)lyrics["lrc"];
                return string.IsNullOrWhiteSpace(lrc) ? null :
                    LoungeLyrics.Parse(lrc, (string)lyrics["tlyric"], (string)lyrics["format"] == "plain");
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
