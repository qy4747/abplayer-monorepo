using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    public sealed partial class BilibiliClient
    {
        internal readonly struct AccountFavorite
        {
            public readonly long Folder;
            public readonly bool Selected;
            internal AccountFavorite(long folder, bool selected) { Folder = folder; Selected = selected; }
        }

        internal bool CanInteract => LoggedIn && SessionVerified && Mid > 0 &&
            !string.IsNullOrEmpty(GetCookieValue(cookies, "bili_jct"));
        internal const string LoginRequired = "请在设置中登录或重新验证 B站账号";
        static string Number(long n) => n.ToString(CultureInfo.InvariantCulture);

        internal IEnumerator ResolveInteractionAid(CatalogMedia media, Action<long> done)
        {
            string uri = media.Uri;
            if (LiveRoomId(uri) > 0 || TryExtractPgcId(uri, out _, out _)) { done(0); yield break; }
            yield return FetchViewInfo(uri, (info, _) =>
            {
                if (info != null && media.Uri == uri)
                {
                    media.BilibiliDescription = info.Description;
                    media.MergeBilibiliStats(info.Stats);
                }
                done(info?.Aid ?? 0);
            });
        }

        static string InteractionError(JObject json, string fallback)
        {
            if (!TryReadInt(json?["code"], out int code)) return fallback;
            if (code == 0) return null;
            if (code == -101 || code == -111) return LoginRequired;
            if (code == 12002 || code == 12052) return "评论区已关闭";
            if (code == 12015 || code == -352) return "请在 B站完成验证后重试";
            string msg = TryReadString(json["message"]);
            return string.IsNullOrWhiteSpace(msg) || msg == "0" ? $"B站请求失败（{code}）" : msg;
        }

        // Only the account's default folder belongs to the playback heart. In
        // particular, removing it must leave all curated folders untouched.
        static AccountFavorite DefaultFolder(JObject json, long mid)
        {
            if (!TryReadInt(json?["code"], out int code) || code != 0 ||
                !(json["data"] is JObject data) || !(data["list"] is JArray list)) return default;
            AccountFavorite result = default;
            foreach (var token in list)
            {
                if (!(token is JObject row) || !TryReadInt(row["attr"], out int flags) || (flags & 2) != 0 ||
                    !TryReadLong(row["id"], out long id) || id <= 0 ||
                    (row["mid"] != null && (!TryReadLong(row["mid"], out long owner) || owner != mid)) ||
                    !TryReadInt(row["fav_state"], out int value) || (value != 0 && value != 1)) continue;
                if (result.Folder != 0) return default;
                result = new AccountFavorite(id, value == 1);
            }
            return result;
        }

        internal IEnumerator ReadAccountFavorite(long aid, Action<AccountFavorite, string> done)
        {
            if (!CanInteract || aid <= 0) { done(default, LoginRequired); yield break; }
            int version = AuthVersion;
            long mid = Mid;
            string url = $"{ApiOrigin}/x/v3/fav/folder/created/list-all?up_mid={mid}&type=2&rid={aid}";
            JObject json = null;
            yield return SendJsonGet(url, (j, _, _, _) => json = j);
            if (AuthVersion != version || Mid != mid || !CanInteract) { done(default, LoginRequired); yield break; }
            var fav = DefaultFolder(json, mid);
            done(fav, fav.Folder > 0 ? null : InteractionError(json, "读取 B站收藏失败") ?? "未找到 B站默认收藏夹");
        }

        // Check identity again immediately before the transport copies the cookies.
        // Writes are never retried. A dropped response may have reached the server.
        IEnumerator PostInteraction(int version, long mid, string path, Dictionary<string,string> form,
            Action<JObject, string> done)
        {
            bool Valid() => version == AuthVersion && mid == Mid && CanInteract;
            if (!Valid()) { done(null, LoginRequired); yield break; }
            form["csrf"] = GetCookieValue(cookies, "bili_jct");
            JObject json = null;
            yield return SendFormPost(ApiOrigin + path, form, (j, _, _) => json = j);
            if (!Valid()) { done(null, "B站账号已变化，请重新查看结果"); yield break; }
            done(json, InteractionError(json, "B站未确认结果，请先刷新查看"));
        }

#if ABPLAYER_PICO
        internal IEnumerator LikeVideo(long aid, Action<string, bool> done)
        {
            if (aid <= 0) { done("当前视频不支持点赞", false); yield break; }
            yield return PostInteraction(AuthVersion, Mid, "/x/web-interface/archive/like",
                new Dictionary<string, string> { ["aid"] = Number(aid), ["like"] = "1" },
                (_, error) => done(error ?? "已点赞", error == null));
        }
#endif

        internal IEnumerator ChangeAccountFavorite(long aid, AccountFavorite before, bool triple,
            Action<string, bool> done)
        {
            if (aid <= 0 || (!triple && before.Folder <= 0)) { done("请先刷新收藏状态", false); yield break; }
            var form = new Dictionary<string,string>();
            if (triple) form["aid"] = Number(aid);
            else
            {
                form["rid"] = Number(aid);
                form["type"] = "2";
                form[before.Selected ? "del_media_ids" : "add_media_ids"] = Number(before.Folder);
            }
            yield return PostInteraction(AuthVersion, Mid, triple ? "/x/web-interface/archive/like/triple" :
                "/x/v3/fav/resource/deal", form, (json, error) =>
                {
                    if (error != null) { done(error, false); return; }
                    favFoldersLoaded = false;
                    if (!triple)
                    {
                        done(before.Selected ? "已从 B站默认收藏夹移除" : "已加入 B站默认收藏夹", true);
                        return;
                    }
                    var data = json["data"] as JObject;
                    bool Ok(string key) => TryReadBool(data?[key], out bool ok) && ok;
                    bool liked = Ok("like"), coin = Ok("coin"), saved = Ok("fav");
                    string Result(bool ok) => ok ? "成功" : "未确认";
                    done(liked && coin && saved ? "已完成 B站三连" :
                        $"点赞{Result(liked)} · 投币{Result(coin)} · 收藏{Result(saved)}", saved);
                });
        }
    }
}
