#if ABPLAYER_PICO
using System;
using System.Collections;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    // Keep the account snapshot with the resolved video, including while the next video is preparing.
    internal sealed class DouyinSession
    {
        internal string Id, AuthorId;
        internal int Version;
        internal float PreloadAt;
        internal bool CanLike, CanCollect, CanFollow, Liked, Collected, Followed;
        internal long Likes, Favorites, Comments;

        internal static bool Supports(ExternalSourceEndpoint ep, string mode) =>
            mode == "douyin" && ep?.Kind == ExternalEndpointKind.LocalBoundService &&
            ep.PackageName == "com.abplayer.provider.mydouyin";

        static bool Flag(JToken value) => value?.Type == JTokenType.Boolean && (bool)value;
        internal static long Count(JToken value) =>
            value?.Type == JTokenType.Integer && long.TryParse(value.ToString(), out long n) ? Math.Max(0, n) : 0;

        internal static DouyinSession Read(JObject json, string id, string author, int version)
        {
            if (string.IsNullOrEmpty(id) || json?["id"]?.ToString() != id || json["actions"] is not JObject a)
                return null;
            return new DouyinSession {
                Id = id, AuthorId = author, Version = version,
                CanLike = Flag(a["canLike"]), CanCollect = Flag(a["canCollect"]), CanFollow = Flag(a["canFollow"]),
                Liked = Flag(a["liked"]), Collected = Flag(a["collected"]), Followed = Flag(a["followed"]),
                Likes = Count(a["likeCount"]), Favorites = Count(a["favoriteCount"]), Comments = Count(a["commentCount"])
            };
        }

        internal bool Apply(string action, bool on, JObject response)
        {
            // The plugin echoes the new flag but returns counts from the original card.
            string field = action switch { "like" => "liked", "collect" => "collected", "follow" => "followed", _ => null };
            if (field == null || response?[field]?.Type != JTokenType.Boolean || Flag(response[field]) != on) return false;
            if (action == "follow") Followed = on;
            if (action == "like" && Liked != on) { Liked = on; Likes = Math.Max(0, Likes + (on ? 1 : -1)); }
            if (action == "collect" && Collected != on) { Collected = on; Favorites = Math.Max(0, Favorites + (on ? 1 : -1)); }
            return true;
        }
    }

    internal sealed partial class ExternalSourceClient
    {
        int douyinVersion;
        internal bool IsCurrent(DouyinSession session) => session != null && cachedStoreVersion == store.StateVersion &&
            session.Version == douyinVersion &&
            DouyinSession.Supports(store.ActiveEndpoint, "douyin");

        internal bool CanPrepareDouyin(CatalogMedia media, DouyinSession current)
        {
            if (!IsCurrent(current) || media.ExternalEndpointId != store.ActiveEndpoint.Id ||
                media.ExternalModeId != "douyin" || !string.IsNullOrEmpty(media.ExternalAuthorChannel)) return false;
            var meta = GetMeta(media);
            return meta is { ModeId: "douyin", IsLive: false, HasPhotos: false, TotalEpisodes: <= 1 } &&
                meta.ItemId != current.Id && ulong.TryParse(meta.ItemId, out _);
        }

        internal IEnumerator ToggleDouyin(DouyinSession session, string action, Action<string> done)
        {
            if (!IsCurrent(session)) { done("插件已切换，请重新打开视频"); yield break; }
            bool on;
            switch (action)
            {
                case "like" when session.CanLike: on = !session.Liked; break;
                case "collect" when session.CanCollect: on = !session.Collected; break;
                case "follow" when session.CanFollow: on = !session.Followed; break;
                default: done("请在抖音插件登录后再试"); yield break;
            }
            var body = new JObject { ["source"] = "douyin", ["id"] = session.Id, ["authorId"] = session.AuthorId,
                ["action"] = action, ["on"] = on };
            yield return SendJson("POST", "/api/v1/play/interact", body.ToString(Formatting.None), 12, (json, _, error) =>
            {
                if (!string.IsNullOrEmpty(error)) done(error);
                else done(IsCurrent(session) && session.Apply(action, on, json) ? "" : "未确认操作结果，请刷新后查看");
            });
        }

        internal IEnumerator DouyinComments(DouyinSession session, string cursor, Action<BilibiliClient.CommentPage> done)
        {
            var page = new BilibiliClient.CommentPage();
            if (!IsCurrent(session)) { page.Error = "插件已切换"; done(page); yield break; }
            var path = "/api/v1/modes/douyin/comments?id=" + Uri.EscapeDataString(session.Id) +
                "&cursor=" + Uri.EscapeDataString(cursor ?? "");
            yield return SendJson("GET", path, null, 12, (json, _, error) =>
            {
                if (!string.IsNullOrEmpty(error)) page.Error = error;
                else if (json == null || !IsCurrent(session)) page.Error = "无法读取抖音评论";
                else
                {
                    page.TotalCount = json["total"] == null ? session.Comments : DouyinSession.Count(json["total"]);
                    if (json["hasMore"]?.Type == JTokenType.Boolean && (bool)json["hasMore"] &&
                        json["nextCursor"]?.Type == JTokenType.String && (string)json["nextCursor"] != cursor)
                        page.Next = (string)json["nextCursor"];
                    if (json["items"] is JArray items)
                        foreach (var token in items)
                            if (token is JObject item && item["text"]?.Type == JTokenType.String)
                                page.Items.Add(new BilibiliClient.Comment {
                                    Name = item["author"]?.ToString() ?? "", Body = (string)item["text"],
                                    Likes = (int)Math.Min(int.MaxValue, DouyinSession.Count(item["likeCount"]))
                                });
                }
                done(page);
            });
        }
    }
}
#endif
