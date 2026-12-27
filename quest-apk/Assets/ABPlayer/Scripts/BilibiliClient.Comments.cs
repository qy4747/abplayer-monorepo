using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    public sealed partial class BilibiliClient
    {
        internal sealed class Comment
        {
            internal long Id, Root;
            internal int Likes, Replies;
            internal string Name, Body;
        }

        internal sealed class CommentPage
        {
            internal readonly List<Comment> Items = new();
            internal string Next;
            internal string Error;
            internal long TotalCount = -1;
        }

        internal IEnumerator Comments(long aid, long root, string cursor, bool newest, Action<CommentPage> done)
        {
            int version = AuthVersion;
            var args = new Dictionary<string,string> { ["type"] = "1", ["oid"] = Number(aid), ["plat"] = "1" };
            JObject json = null;
            int page = 1;
            if (root == 0)
            {
                args["mode"] = newest ? "2" : "3";
                args["pagination_str"] = new JObject { ["offset"] = cursor ?? "" }.ToString(Formatting.None);
                args["web_location"] = "1315875";
                yield return GetWbiJson("/x/v2/reply/wbi/main", null, args, (j, _) => json = j);
            }
            else
            {
                if (int.TryParse(cursor, out int n) && n > 0) page = n;
                string url = $"{ApiOrigin}/x/v2/reply/reply?type=1&oid={aid}&root={root}&pn={page}&ps=20";
                yield return SendJsonGet(url, (j, _, _, _) => json = j);
            }
            var result = new CommentPage();
            result.Error = AuthVersion == version ? InteractionError(json, "读取评论失败") : "账号已切换";
            if (result.Error == null && json?["data"] is JObject data)
            {
                var ids = new HashSet<long>();
                void Add(JArray replies)
                {
                    if (replies == null) return;
                    foreach (var item in replies)
                    {
                        if (!(item is JObject row) || !TryReadLong(row["rpid"], out long id) || id <= 0 ||
                            !(row["content"] is JObject content) || !ids.Add(id)) continue;
                        string message = TryReadString(content["message"]);
                        if (string.IsNullOrWhiteSpace(message)) continue;
                        TryReadInt(row["like"], out int likes);
                        TryReadInt(row["rcount"], out int count);
                        result.Items.Add(new Comment { Id = id, Root = root > 0 ? root : id, Body = message,
                            Name = TryReadString((row["member"] as JObject)?["uname"], "B站用户"),
                            Likes = likes, Replies = count });
                    }
                }
                if (root == 0 && string.IsNullOrEmpty(cursor)) Add(data["top_replies"] as JArray);
                Add(data["replies"] as JArray);
                if (root == 0 && data["cursor"] is JObject nav)
                {
                    long allCount = ReadStatCount(nav["all_count"]);
                    if (allCount >= 0) result.TotalCount = allCount;
                    if (!CatalogMedia.Flag(nav["is_end"]))
                    {
                        string offset = TryReadString((nav["pagination_reply"] as JObject)?["next_offset"]);
                        if (!string.IsNullOrEmpty(offset) && offset != cursor) result.Next = offset;
                    }
                }
                if (root == 0 && result.TotalCount < 0 && data["page"] is JObject rootPage)
                {
                    long acount = ReadStatCount(rootPage["acount"] ?? rootPage["count"]);
                    if (acount >= 0) result.TotalCount = acount;
                }
                if (root > 0 && data["page"] is JObject paging && TryReadInt(paging["count"], out int total) &&
                    TryReadInt(paging["size"], out int size) && size > 0 && (long)page * size < total)
                    result.Next = Number(page + 1);
            }
            else result.Error ??= "未收到有效评论数据";
            done(result);
        }

        internal IEnumerator SendComment(long aid, Comment replyTo, string message, Action<string> done)
        {
            message = message?.Trim();
            if (aid <= 0 || string.IsNullOrEmpty(message) || message.Length > 1000 ||
                (replyTo != null && (replyTo.Id <= 0 || replyTo.Root <= 0)))
            { done("请检查评论内容和回复对象"); yield break; }
            var args = new Dictionary<string,string>
            {
                ["type"] = "1", ["oid"] = Number(aid), ["message"] = message, ["plat"] = "1"
            };
            if (replyTo != null)
            {
                args["root"] = Number(replyTo.Root);
                args["parent"] = Number(replyTo.Id);
            }
            yield return PostInteraction(AuthVersion, Mid, "/x/v2/reply/add", args, (json, error) =>
            {
                var result = json?["data"] as JObject;
                if (error == null && !((TryReadLong(result?["rpid"], out long id) ||
                    TryReadLong((result?["reply"] as JObject)?["rpid"], out id)) && id > 0))
                    error = "B站未返回评论编号，请刷新核对";
                done(error);
            });
        }
    }
}
