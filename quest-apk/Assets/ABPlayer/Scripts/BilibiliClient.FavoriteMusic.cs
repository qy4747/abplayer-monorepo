using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    public sealed partial class BilibiliClient
    {
        internal sealed class FavoriteMusic : ILoungeMusicSource
        {
            internal const string Unavailable = "视频已失效或没有独立音轨";
            readonly BilibiliClient client;
            readonly long mid;
            readonly int auth;
            readonly HashSet<string> selected;
            readonly Func<int> browseVersion;

            public string Key => "bili-music/" + mid;
            public string Title => "B站收藏夹";
            internal bool Current => mid > 0 && client.LoggedIn && client.Mid == mid && client.AuthVersion == auth;
            internal static string PrefKey(long account) => "ABPlayer.Lounge.BiliFolders." + account;
            internal static string LyricsKey(long account) => "ABPlayer.Lounge.BiliLyrics." + account;
            internal static bool OnlineLyrics(long account) => PlayerPrefs.GetInt(LyricsKey(account), 0) == 1;
            internal static HashSet<string> Selection(long account) =>
                new(PlayerPrefs.GetString(PrefKey(account), "").Split(',', StringSplitOptions.RemoveEmptyEntries));

            internal FavoriteMusic(BilibiliClient client, HashSet<string> selected, Func<int> browseVersion = null)
            {
                this.client = client;
                mid = client.Mid;
                auth = client.AuthVersion;
                this.selected = selected;
                this.browseVersion = browseVersion;
            }

            static LoungeFile Cover(string url) => LoungeIO.HttpUrl(url) ? new LoungeFile { Url = url } : null;

            public IEnumerator Browse(LoungeQuery query, Action<LoungeListing, string> done)
            {
                var list = new LoungeListing();
                if (!Current) { done(null, "请到设置登录 B站"); yield break; }
                foreach (var folder in client.FavoriteFolders)
                {
                    string id = folder.Id.ToString(CultureInfo.InvariantCulture);
                    if (!selected.Contains(id)) continue;
                    list.Items.Add(new LoungeItem
                    {
                        Source = this, Kind = LoungeKind.Album, Id = id, Title = folder.Title,
                        Artist = folder.MediaCount + " 个视频", Cover = Cover(folder.Cover)
                    });
                }
                if (string.IsNullOrWhiteSpace(query.Search)) { done(list, ""); yield break; }
                yield return ReadTracks(list.Items, query.Search.Trim(), done);
            }

            public IEnumerator Detail(LoungeItem item, Action<LoungeDetail, string> done)
            {
                yield return ReadTracks(new[] { item }, "", (tracks, error) =>
                {
                    if (tracks == null) { done(null, error); return; }
                    var detail = new LoungeDetail { Title = item.Title };
                    detail.Routes.Add((item.Id, item.Title, tracks.Items));
                    done(detail, error);
                });
            }

            IEnumerator ReadTracks(IEnumerable<LoungeItem> folders, string keyword, Action<LoungeListing, string> done)
            {
                var list = new LoungeListing();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                int? version = browseVersion?.Invoke();
                bool Stale() => !Current || version != browseVersion?.Invoke();
                foreach (var folder in folders)
                {
                    if (!selected.Contains(folder.Id)) { done(null, "请重新选择收藏夹"); yield break; }
                    string previous = null;
                    int emptyPages = 0;
                    for (int pn = 1; ; pn++)
                    {
                        if (Stale()) yield break;
                        var page = new CatalogPage();
                        yield return client.BrowseAccountFavorites(folder.Id, pn, page, keyword, exactFolder: true);
                        if (Stale()) yield break;
                        if (!string.IsNullOrEmpty(page.Message)) { done(null, page.Message); yield break; }
                        string first = page.Items.FirstOrDefault()?.Uri;
                        emptyPages = first == null ? emptyPages + 1 : 0;
                        if (first != null && first == previous || emptyPages > CatalogPaginationRules.MaxSkippedEmptyPages &&
                            !string.IsNullOrEmpty(page.Next))
                        {
                            done(null, "收藏夹分页异常，请刷新重试");
                            yield break;
                        }
                        previous = first;
                        foreach (var media in page.Items)
                        {
                            string bv = ExtractBvid(media.Uri);
                            if (bv.Length == 0 || !seen.Add(bv)) continue;
                            void Add(PlaybackPartInfo part)
                            {
                                list.Items.Add(new LoungeItem
                                {
                                    Source = this, Kind = LoungeKind.Track, Id = bv, Album = folder.Title,
                                    Index = part?.Page ?? 1, Episode = part?.Cid.ToString(CultureInfo.InvariantCulture),
                                    Title = part == null ? media.Title : string.IsNullOrWhiteSpace(part.Label)
                                        ? $"{media.Title} · P{part.Page}" : part.Label,
                                    Artist = media.Author, Cover = Cover(media.Cover),
                                    Seconds = (int)(part?.DurationSeconds ?? media.Duration)
                                });
                            }
                            if (media.BilibiliPartCount <= 1) { Add(null); continue; }
                            ViewInfo info = null;
                            string error = "";
                            yield return client.FetchViewInfo(bv, (v, e) => { info = v; error = e; }, music: true);
                            if (Stale()) yield break;
                            if (error == Unavailable) continue;
                            // Keep the video in order and let Play resolve its default CID on demand.
                            if (info == null) { Add(null); continue; }
                            foreach (var part in info.Parts)
                                if (part.Cid > 0) Add(part);
                        }
                        if (string.IsNullOrEmpty(page.Next)) break;
                    }
                }
                done(list, "");
            }

            public IEnumerator Play(LoungeItem track, string quality, Action<LoungeSong, string> done)
            {
                if (!Current) { done(null, "B站账号已变更"); yield break; }
                string error = "";
                if (!long.TryParse(track.Episode, out long cid))
                {
                    ViewInfo info = null;
                    yield return client.FetchViewInfo(track.Id, (v, e) => { info = v; error = e; }, music: true);
                    if (!Current) yield break;
                    cid = info?.DefaultCid ?? 0;
                }
                if (cid <= 0) { done(null, string.IsNullOrEmpty(error) ? Unavailable : error); yield break; }
                JObject data = null;
                yield return client.FetchDashPlayUrl(track.Id, cid, "auto", false,
                    (d, e) => { data = d; error = e; }, audioOnly: true);
                if (!Current) yield break;
                var audio = data?["dash"]?["audio"] is JArray tracks ? client.PickBestStereoAacAudio(tracks) : null;
                if (audio == null) { done(null, error ?? Unavailable); yield break; }
                done(new LoungeSong
                {
                    Audio = new LoungeFile { Id = cid.ToString(CultureInfo.InvariantCulture), Url = audio.Urls[0], Headers = CreateMediaHeaders() },
                    BilibiliUrls = audio.Urls.ToArray(), BilibiliRangeCompat = BilibiliPlaybackSettings.OverseasCompatibility,
                    Mime = audio.MimeType, Cover = track.Cover, Title = track.Title, Artist = track.Artist,
                    Album = track.Album, Seconds = track.Seconds
                }, "");
            }

            public IEnumerator Lyrics(LoungeItem track, LoungeSong song, Action<LoungeLyrics> done)
            {
                if (!Current || !long.TryParse(song.Audio.Id, out long cid)) { done(null); yield break; }
                List<PlaybackSubtitleOption> options = null;
                string title = "";
                yield return client.FetchPlayerSubtitles(track.Id, 0, cid, list => options = list, name => title = name);
                if (!Current) yield break;
                var option = options?.Where(o => !o.IsAi)
                    .OrderByDescending(o => o.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
                if (option != null)
                {
                    SubtitleTrack subtitles = null;
                    yield return client.DownloadBilibiliSubtitleTrack(option, (s, _) => subtitles = s);
                    if (!Current) yield break;
                    if (subtitles?.Cues.Count > 0)
                    {
                        var lyrics = new LoungeLyrics();
                        foreach (var cue in subtitles.Cues)
                            lyrics.Lines.Add((cue.StartMs, cue.Text, cue.Translation ?? ""));
                        done(lyrics);
                        yield break;
                    }
                }
                if (title.Length == 0 || song.Seconds <= 0 || !OnlineLyrics(mid)) { done(null); yield break; }
                LoungeLyrics match = null;
                yield return Lookup(title, track.Title, song.Seconds, l => match = l);
#if UNITY_ANDROID && !UNITY_EDITOR
                if (match == null && Current && OnlineLyrics(mid))
                {
                    string alternate = "", video = "";
                    try
                    {
                        using var icu = new AndroidJavaClass("android.icu.text.Transliterator");
                        using var converter = icu.CallStatic<AndroidJavaObject>("getInstance", "Hans-Hant");
                        alternate = converter.Call<string>("transliterate", title);
                        video = converter.Call<string>("transliterate", track.Title);
                    }
                    catch (AndroidJavaException) { }
                    if (!string.IsNullOrEmpty(alternate) && alternate != title && !string.IsNullOrEmpty(video))
                        yield return Lookup(alternate, video, song.Seconds, l => match = l);
                }
#endif
                done(Current && OnlineLyrics(mid) ? match : null);
            }

            static IEnumerator Lookup(string title, string video, int seconds, Action<LoungeLyrics> done)
            {
                var request = new LoungeFile { Url = "https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(title) };
                request.Headers["User-Agent"] = "ABPlayer (VR music player)";
                yield return LoungeIO.Run(() =>
                {
                    var rows = JArray.Parse(Encoding.UTF8.GetString(LoungeIO.Bytes(request, false)));
                    return LoungeRules.MatchSyncedLyrics(title, video, seconds, rows.OfType<JObject>().Select(row =>
                        ((string)row["trackName"], (string)row["artistName"], (double?)row["duration"] ?? 0, (string)row["syncedLyrics"])));
                }, (lyrics, _) => done(lyrics));
            }
        }
    }
}
