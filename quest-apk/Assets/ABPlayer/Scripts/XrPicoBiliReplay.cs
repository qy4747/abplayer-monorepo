#if ABPLAYER_PICO && UNITY_ANDROID && DEVELOPMENT_BUILD
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

namespace ABPlayer
{
    public sealed partial class XrReplay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void RegisterPicoBili() =>
            RegisterExternalPreset("pico-bili", (host, home, player) => host.PicoBili(home, player));

        IEnumerator PicoBili(CatalogHomeView home, MyVulkanSurfacePlugin player)
        {
            var net = Find<NetworkManager>();
            var bili = home.Repository.Bilibili;
            Require(net.Connections.IsPreview && FixtureOrigin == "http://127.0.0.1:18791" &&
                bili.ResolveApiOrigin() == FixtureOrigin && !bili.LoggedIn, "expected isolated Bilibili fixture");
            var previousQuality = player.PreferredQualityKey;
            try
            {
                yield return PicoBiliAuth(bili);
                CatalogMedia plain = null;
                yield return PicoBiliLibrary(bili, media => plain = media);
                yield return PicoBiliSources(bili, plain);
                player.SetPreferredQualityKey("720p", false);
                yield return PicoBiliPlayer(home, player, plain);
            }
            finally
            {
                player.SetPreferredQualityKey(previousQuality, false);
                if (bili.LoggedIn) bili.Logout();
            }
            CatalogPage blocked = null;
            yield return bili.Browse(new CatalogBrowseState { Tab = "favorite" }, "", p => blocked = p);
            Require(!bili.LoggedIn && bili.Mid == 0 && bili.FavoriteFolders.Count == 0 &&
                blocked.Items.Count == 0 && !string.IsNullOrEmpty(blocked.Message), "account data survived logout");
            Record("bili-logout", new { blocked = true, temporary = net.Connections.IsPreview });
        }

        IEnumerator PicoBiliAuth(BilibiliClient bili)
        {
            yield return bili.EnsureVisitorCookies();
            Require(bili.GetVisitorCookieSeedHeader().Contains("buvid3="), "visitor cookies missing");
            BilibiliQrStartResult qr = null;
            BilibiliQrPollResult result = null;
            yield return bili.StartQrLogin(r => qr = r);
            Require(qr.Ok && qr.Url.StartsWith(FixtureOrigin + "/login/", StringComparison.Ordinal), "unexpected QR origin");
            foreach (var expected in new[] { "waiting", "scanned", "expired" })
            {
                yield return bili.PollQrLogin(qr.QrCodeKey, r => result = r);
                Require(result.Status == expected && !bili.LoggedIn, "QR state " + expected + " got " + result.Status);
            }
            yield return bili.StartQrLogin(r => qr = r);
            Require(qr.Ok && qr.Url.StartsWith(FixtureOrigin + "/login/", StringComparison.Ordinal), "QR renewal failed");
            yield return bili.PollQrLogin(qr.QrCodeKey, r => result = r);
            Require(result.Status == "confirmed" && result.Verified && bili.Mid == 9527001, "QR confirmation failed");
            bili.Logout();
            const string expired = "SESSDATA=fixture-expired";
            yield return bili.CompleteCookieHeaderLogin(expired, r => result = r);
            Require(result.Status == "failed" && !bili.LoggedIn && bili.Mid == 0, "accepted expired session");
            yield return bili.CompleteCookieHeaderLogin(
                "SESSDATA=fixture_web_sess,1790000000,abcd*11; bili_jct=fixture_csrf; DedeUserID=9527001", r => result = r);
            Require(result.LoggedIn && result.Verified && bili.LoggedIn && bili.Mid == 9527001, "cookie verification failed");
            int version = bili.AuthVersion;
            yield return bili.CompleteCookieHeaderLogin(expired, r => result = r);
            Require(result.Status == "failed" && bili.LoggedIn && bili.Mid == 9527001 &&
                bili.AuthVersion == version, "invalid candidate replaced verified session");
            Record("bili-auth", new { qrExpired = true, qrConfirmed = true, rejected = 2, cookieVerified = true });
        }

        IEnumerator PicoBiliLibrary(BilibiliClient bili, Action<CatalogMedia> done)
        {
            List<string> suggestions = null;
            yield return bili.FetchSearchSuggestions("plain", values => suggestions = values);
            Require(suggestions.SequenceEqual(new[] { "plain calibration", "plain cinema" }), "unexpected suggestions");
            CatalogPage page = null;
            IEnumerator Browse(string tab, string search = "", string cursor = "") =>
                bili.Browse(new CatalogBrowseState { Tab = tab, Search = search, FavFolderId = "101" }, cursor, p => page = p);
            yield return Browse("recommend", "plain");
            Require(page.Items.Count == 1 && page.Items[0].Title == "Plain calibration", "search failed");
            var plain = page.Items[0];
            yield return Browse("history");
            Require(page.Items.Count == 1 && page.Items[0].BilibiliCid == 3000000 &&
                page.Items[0].ResumeSeconds == 12, "history lost P2 bookmark");
            yield return Browse("toview");
            Require(page.Items.Count == 2 && page.Items[0].BilibiliCid == 3000000 &&
                page.Items[0].ResumeSeconds == 5, "watch later lost P2 bookmark");
            yield return Browse("favorite");
            Require(bili.FavoriteFolders.Count == 1 && bili.FavoriteFolders[0].Id == 101 &&
                page.Items.Count == 1 && page.Items[0].Title == plain.Title && page.Next == "2", "favorite folder/filter failed");
            yield return Browse("favorite", cursor: page.Next);
            Require(page.Items.Count == 1 && page.Items[0].Title != plain.Title && string.IsNullOrEmpty(page.Next),
                "favorite pagination failed");
            yield return bili.ReportPlaybackHeartbeat(1000000, 2000000, 2);
            Record("bili-library", new { suggestions = suggestions.Count, history = 1, watchLater = 2, favoritePages = 2 });
            done(plain);
        }

        static void RequirePicoBiliStream(PlaybackSourceDescriptor source)
        {
            bool Local(string url) => url.StartsWith(FixtureOrigin + "/", StringComparison.Ordinal);
            Require(source != null && source.HasVideo && source.PrimaryVideoUrl.StartsWith(FixtureOrigin + "/bili-media/",
                StringComparison.Ordinal) && (source.IsDualTrack && source.VideoTrack.Urls.All(Local) &&
                source.AudioTrack.Urls.All(Local) || source.IsDurl && source.DurlSegments.All(segment => segment.Urls.All(Local))),
                "expected loopback-only DASH/DURL");
        }

        IEnumerator PicoBiliSources(BilibiliClient bili, CatalogMedia plain)
        {
            BilibiliClient.ClassifyQualityTier(125, 3840, 2160, 30, out var hdr4, out var label4, out int rank4);
            BilibiliClient.ClassifyQualityTier(125, 1920, 1080, 30, out var hdr1, out var label1, out int rank1);
            BilibiliClient.ClassifyQualityTier(116, 1920, 1080, 60, out var highRate, out _, out int rank60);
            Require(hdr4 == "4k_hdr" && hdr1 == "1080p_hdr" && highRate == "1080p60" && label4.Contains("HDR") &&
                label1.Contains("HDR") && rank4 > rank60 && rank60 > rank1, "HDR resolution/rate tiers");
            PlaybackSourceDescriptor source = null;
            yield return bili.ResolveOnlineSource(plain, 1, "4k", d => source = d, forceRefresh: true);
            RequirePicoBiliStream(source);
            Require(source.Cid == 2000000 && source.Parts.Count == 2 && source.Qualities.All(q => q.Qn != 126),
                "missing parts or unsupported Dolby tier");
            bool sdr, hdr;
            using (var probe = new AndroidJavaClass("com.abplayer.xr.DecodeCapabilities"))
            {
                sdr = probe.CallStatic<bool>("supports", "video/hevc", 3840, 2160, 30f, false);
                hdr = probe.CallStatic<bool>("supports", "video/hevc", 3840, 2160, 30f, true);
            }
            var four = source.Qualities.SingleOrDefault(q => q.Key == "4k" && q.Available);
            var fourHdr = source.Qualities.SingleOrDefault(q => q.Key == "4k_hdr" && q.Available);
            Require((sdr ? four != null && four.Qn == 120 : four == null) &&
                    (hdr ? fourHdr != null && fourHdr.Qn == 125 : fourHdr == null) &&
                    (sdr ? source.ActiveQuality == "4k" : (hdr ? source.ActiveQuality == "4k_hdr" : source.ActiveQuality != "4k" && source.ActiveQuality != "4k_hdr")),
                "DASH tiers disagree with hardware capabilities");
            Record("bili-quality", new { sdr4k = sdr, hdr4k = hdr, label4, label1, source.ActiveQuality, source.IsDurl,
                available = source.Qualities.Where(q => q.Available).Select(q => q.Qn).ToArray() });
            var resume = new CatalogMedia { Source = "bilibili", Uri = plain.Uri, BilibiliCid = 3000000, ResumeSeconds = 4.5 };
            yield return bili.ResolveOnlineSource(resume, 0, "720p", d => source = d, forceRefresh: true);
            RequirePicoBiliStream(source);
            Require(source.PartPage == 2 && source.Cid == 3000000 && source.StartPositionMs == 4500, "resume by CID failed");
            foreach (int ep in new[] { 78002, 78099, 99999 })
            {
                var episode = new CatalogMedia { Source = "bilibili", Uri = "ep" + ep };
                yield return bili.ResolveOnlineSource(episode, 0, "720p", d => source = d, forceRefresh: true);
                if (ep == 99999)
                {
                    Require(!source.HasVideo && !string.IsNullOrEmpty(source.Error), "unknown episode silently substituted");
                    continue;
                }
                RequirePicoBiliStream(source);
                Require(source.IsPgc && source.BilibiliEpisodeId == ep && source.Parts.Count == 3 &&
                    source.PartPage == (ep == 78002 ? 2 : 3) && source.Cid == (ep == 78002 ? 6000002 : 6000099),
                    "PGC episode mismatch: " + ep);
            }
            Record("bili-episodes", new { cidResumeMs = 4500, regular = true, special = true, missingRejected = true });
        }

        IEnumerator PicoBiliPlayer(CatalogHomeView home, MyVulkanSurfacePlugin player, CatalogMedia plain)
        {
            var manager = PlayerApp.GetVideoPlayerManager();
            home.Play(plain, force2D: true);
            bool Playing() => player.HasFrame && player.FlatVideoVisible && player.IsPlaying.Value &&
                player.PositionMs > 350 && manager.PartCount == 2 && !manager.IsSwitching && !player.resumeTransitionActive;
            yield return Until("bili-first-frame", Playing, 24);
            var top = Find<TopBarPanelView>();
            var sub = top.SubtitleController;
            var dm = top.DanmakuController;
            yield return Until("bili-cc", () => sub.AvailableBilibiliTracks?.Count >= 2 &&
                sub.ActiveTrack?.Cues.Count >= 2 && sub.ActiveTrack.Cues[0].Text.Contains("B站端侧官方中文字幕校准"), 16);
            yield return Until("bili-danmaku", () => dm.LoadedCount >= 6 && dm.ActiveCount > 0 &&
                dm.MeshRenderer?.ActiveQuadCount > 0 && dm.LastFlatBandBottomOffsetAboveScreen > .005f, 16);
            var texture = player.VideoTexture;
            Require(texture.width == 1280 && texture.height == 720 && player.NativeBuffersThisSelection > 2,
                "expected decoded 720p fixture");
            Record("bili-video", new { texture.width, texture.height, dm.LoadedCount, dm.ActiveCount,
                tracks = sub.AvailableBilibiliTracks.Count, player.NativeBuffersThisSelection });
            yield return SweepCheckpoint("bili-video");
            sub.SelectBilibiliTrack(1);
            yield return Until("bili-ai", () => sub.ActiveBilibiliTrackIndex == 1 && sub.ActiveTrack?.Kind == "platform_asr", 12);
            player.SeekToPosition(.90f);
            yield return Until("bili-part-two", () => Playing() && manager.CurrentPartPage == 2 &&
                sub.ActiveTrack?.Cues.Count > 0 && sub.ActiveTrack.Cues[0].Text.StartsWith("P2", StringComparison.Ordinal), 24);
            Record("bili-switch", new { ai = true, manager.CurrentPartPage, player.PositionMs });
            manager.Pause();
            AcquireReplayInput();
            yield return Until("account-heart-ready", () => top.TopBarLikeButton.IsInteractable() &&
                top.TopBarLikeButtonImage.color.a > .9f);
            bool Saved() => top.TopBarLikeButtonImage.sprite == top.LikeSprite;
            Require(!Saved(), "non-default folder lit the heart");
            yield return Click(top.TopBarLikeButton, "save-account");
            yield return Until("favorite-on", Saved);
            Require(!home.Repository.IsFavorite(plain), "Bilibili click wrote a local bookmark");
            yield return Click(top.TopBarLikeButton, "remove-account");
            yield return Until("favorite-off", () => !Saved());
            IEnumerator Hold()
            {
                yield return new WaitForSecondsRealtime(.9f);
                Require(!Saved() && top.TopBarLikeButton.IsInteractable() &&
                    top.TopBarLikeButton.GetComponent<BilibiliHeartPress>().Held, "lost heart or submitted before release");
            }
            IEnumerator CancelHold()
            {
                yield return Hold();
                top.TopBarLikeButton.GetComponent<BilibiliHeartPress>().Cancel();
            }
            yield return Click(top.TopBarLikeButton, "cancel-triple", CancelHold);
            Require(!Saved() && top.TopBarLikeButton.IsInteractable(), "cancelled long press submitted");
            yield return Click(top.TopBarLikeButton, "hold-triple", Hold);
            yield return Until("triple-readback", () => Saved() && top.TopBarLikeButton.IsInteractable());

            Button Named(Transform root, string name) => root.GetComponentsInChildren<Button>(false).First(b => b.name == name);
            yield return Click(Named(home.Presentation.PlayControls, "评论"), "open-comments");
            var drawer = home.Drawer;
            TMP_Text Label(string name) => drawer.Front.GetComponentsInChildren<TMP_Text>(false).FirstOrDefault(t => t.name == name);
            yield return Until("comments-list", () => drawer.CommentsOpen && Label("Comment 81001"));
            yield return Click(Named(drawer.Front, "下一页"), "comments-next");
            yield return Until("comments-page-two", () => Label("Comment 81009"));
            var field = drawer.Front.GetComponentInChildren<TMP_InputField>();
            field.text = "切换时保留草稿";
            yield return Click(Named(drawer.Front, "简介"), "open-intro");
            yield return Until("intro-visible", () => Label("Intro body") && Label("Intro author"));
            Require(Label("Intro body").text.Contains("第二段　检查字幕位置"), "missing introduction after switching to P2");
            Require(Label("Intro title").text == plain.Title && !Label("Comment 81009"), "mixed introduction and comments");
            yield return new WaitForSecondsRealtime(.6f);
            yield return Click(Named(drawer.Front, "评论"), "back-to-comments");
            Require(Label("Comment 81009") && field.text == "切换时保留草稿", "description reset page or draft");
            field.text = "";
            yield return Click(Named(drawer.Front, "上一页"), "comments-prev");
            yield return Until("comments-reloaded", () => Label("Comment 81001"));
            var send = Named(drawer.Front, "发送评论");
            field.ActivateInputField();
            yield return Until("comments-keyboard", () => field.isFocused && field.touchScreenKeyboard != null &&
                field.touchScreenKeyboard.active);
            field.DeactivateInputField();
            yield return Until("comments-keyboard-closed", () => !field.isFocused && !TouchScreenKeyboard.visible &&
                OVRManager.hasInputFocus);
            field.text = "refuse";
            yield return Click(send, "comment-rejected");
            yield return Until("comments-draft", () => field.text == "refuse" && send.IsInteractable() &&
                Label("Comment result").text == "拒绝测试评论");
            field.text = "测试 & 评论";
            yield return Click(send, "post-comment");
            yield return Until("comments-posted", () => field.text == "" && Label("Comment 81001"));
            yield return Click(Named(drawer.Front, "1 条回复"), "open-thread");
            yield return Until("nested-comments", () => Label("Comment 81102"));
            Named(drawer.Front, "Reply 81102").onClick.Invoke();
            field.DeactivateInputField();
            field.text = "回复 + 1";
            yield return Click(Named(drawer.Front, "简介"), "thread-intro");
            Require(drawer.DismissStep() && Label("Comment 81102") && field.text == "回复 + 1",
                "back from intro lost nested reply");
            yield return Click(send, "post-reply");
            yield return Until("reply-posted", () => field.text == "" && Label("Comment 81102"));
            Require(drawer.DismissStep() && drawer.CommentsOpen, "thread back escaped the drawer");
            yield return Until("comments-back", () => Label("Comment 81001"));
            yield return Click(Named(drawer.Front, "关闭"), "close-comments");
            Require(!drawer.IsOpen && manager.CurrentPartPage == 2 && player.HasFrame, "closing comments left playback");
            Record("bili-interactions", new { account = true, triple = true, thread = true, comment = true });
            string ended = string.Join("\u001f", player.CurrentTrackId, player.currentTrackedContentId, player.currentTrackedPlaySessionId, "");
            player.SeekToPosition(.90f);
            manager.Play();
            yield return Until("bili-return", () => home.Grid.isActiveAndEnabled && !player.HasFrame, 15);
            player.OnPlaybackEnded(ended);
            yield return Frames(3);
            Require(home.Grid.isActiveAndEnabled && !player.HasFrame, "late end event navigated twice");
            Record("bili-end", new { continuedPart = true, returned = true });
        }
    }
}
#endif
