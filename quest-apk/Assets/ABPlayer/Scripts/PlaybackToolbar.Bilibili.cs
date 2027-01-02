using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    internal sealed partial class PlaybackToolbar
    {
        BilibiliHeartPress heartPress;
        readonly Button commentsButton;
        readonly TMP_Text commentsLabel;
        float commentsButtonWidth = 64f;
        string lastCommentsLabel = "评论";
        int observedStatsRevision = -1;
        bool lastCommentsSelected;
        void SetCommentsVisible(bool visible)
        {
            if (!commentsButton || commentsButton.gameObject.activeSelf == visible) return;
            commentsButton.gameObject.SetActive(visible);
            ApplyTitleAndTooltipLayout(lastTipVisible, lastTipText, true);
        }

        void RefreshCommentsButtonSelection()
        {
            if (!commentsButton) return;
            bool open = home && home.Drawer && home.Drawer.CommentsOpen;
            if (open == lastCommentsSelected) return;
            lastCommentsSelected = open;
            SetPillSelected(commentsButton, open);
        }

        void RefreshCommentsButtonLabel()
        {
            if (!commentsButton || !commentsLabel) return;
            string nextLabel = BilibiliStatsRules.FormatCommentsButtonLabel(feed?.catalogMedia?.BilibiliStats);
            if (string.Equals(nextLabel, lastCommentsLabel, StringComparison.Ordinal)) return;
            lastCommentsLabel = nextLabel;
            commentsLabel.text = nextLabel;
            float nextWidth = string.Equals(nextLabel, "评论", StringComparison.Ordinal)
                ? 64f
                : Mathf.Clamp(Mathf.Ceil(commentsLabel.GetPreferredValues(nextLabel).x) + 26f, 64f, 136f);
            if (!Mathf.Approximately(nextWidth, commentsButtonWidth))
            {
                commentsButtonWidth = nextWidth;
                Box((RectTransform)commentsButton.transform, titleStart, 9f, commentsButtonWidth, 40f);
                if (commentsButton.gameObject.activeSelf)
                    ApplyTitleAndTooltipLayout(lastTipVisible, lastTipText, true);
            }
        }

        void OpenComments()
        {
            if (!SocialCurrent(socialVersion) || socialAid <= 0 || !home || !home.Drawer) return;
            heartPress.Cancel();
            if (home.Drawer.CommentsOpen)
            {
                home.Drawer.CloseByUser();
                RefreshCommentsButtonSelection();
                return;
            }
            view.CloseAllAdjustments();
            home.Drawer.OpenComments(feed.catalogMedia, socialAid);
            RefreshCommentsButtonSelection();
        }
        BilibiliClient.AccountFavorite accountFavorite;
        bool readingHeart, writingHeart, resolvedHeart, checkedFolder, verified;
        long socialAid, boundAid, account;
        int socialVersion, authVersion;
        float checkAt;
        string heartError;
        BilibiliClient Bili => repository.Bilibili;
        bool BiliFeed => feed?.catalogMedia?.Source == "bilibili" && repository != null;
        bool SocialCurrent(int version) => version == socialVersion && view && manager && BiliFeed &&
            ReferenceEquals(manager.CurrentPlayingFeed, feed) && Bili.AuthVersion == authVersion &&
            Bili.Mid == account && boundAid == feed.bilibiliAid;

        bool FollowingRecommendations => home && home.Drawer && home.Drawer.ShowingRecommendations;

        void ResetSocial(bool followVideo = false)
        {
            SetCommentsVisible(false);
            if (followVideo && FollowingRecommendations && feed.sourceDescriptor?.IsBilibiliLive != true &&
                BilibiliClient.LiveRoomId(feed.catalogMedia.Uri) <= 0)
                home.Drawer.FollowRecommendations(feed.catalogMedia, feed.bilibiliAid);
            else if (home && home.Drawer && home.Drawer.CommentsOpen && !home.Drawer.ExternalCommentsOpen)
                home.Drawer.Close();
            socialVersion++;
            if (heartPress) heartPress.Cancel();
            accountFavorite = default;
            writingHeart = readingHeart = resolvedHeart = checkedFolder = false;
            heartError = null;
            account = 0;
            boundAid = -1;
            authVersion = -1;
            socialAid = 0;
            observedStatsRevision = -1;
            RefreshCommentsButtonLabel();
            RefreshCommentsButtonSelection();
            checkAt = Time.unscaledTime + .2f;
        }

        void UpdateSocial()
        {
            if (!ReferenceEquals(manager.CurrentPlayingFeed, feed)) return;
            if (authVersion != Bili.AuthVersion || account != Bili.Mid || boundAid != feed.bilibiliAid ||
                verified != Bili.SessionVerified)
            {
                ResetSocial(followVideo: true);
                authVersion = Bili.AuthVersion;
                verified = Bili.SessionVerified;
                account = Bili.Mid;
                socialAid = boundAid = feed.bilibiliAid;
                resolvedHeart = socialAid > 0 || feed.sourceDescriptor?.IsBilibiliLive == true ||
                    BilibiliClient.LiveRoomId(feed.catalogMedia.Uri) > 0;
                observedStatsRevision = feed?.catalogMedia?.BilibiliStats?.Revision ?? -1;
                RefreshBiliHeart();
            }
            int currentStatsRevision = feed?.catalogMedia?.BilibiliStats?.Revision ?? -1;
            if (currentStatsRevision != observedStatsRevision)
            {
                observedStatsRevision = currentStatsRevision;
                RefreshCommentsButtonLabel();
            }
            bool restore = home && home.Drawer && home.Drawer.WantsComments(false) && player.HasFrame &&
                !player.IsPanoMode.Value && !manager.IsSwitching && !manager.HasTerminalPlaybackError &&
                feed.sourceDescriptor?.IsBilibiliLive != true && BilibiliClient.LiveRoomId(feed.catalogMedia.Uri) <= 0;
            if (restore && socialAid > 0) home.Drawer.OpenComments(feed.catalogMedia, socialAid);
            RefreshCommentsButtonSelection();
            if (FollowingRecommendations && manager.HasTerminalPlaybackError) home.Drawer.Close();
            if (!player.HasFrame || ((resolvedHeart || (!FollowingRecommendations && !restore)) &&
                (!view.topbarCanvasGroup || view.topbarCanvasGroup.alpha < .1f)) ||
                Time.unscaledTime < checkAt || readingHeart || writingHeart) return;
            int version = socialVersion;
            if (!resolvedHeart)
            {
                resolvedHeart = true;
                readingHeart = true;
                home.Network.StartCoroutine(Bili.ResolveInteractionAid(feed.catalogMedia, aid =>
                {
                    if (!SocialCurrent(version)) return;
                    readingHeart = false;
                    socialAid = aid;
                    if (FollowingRecommendations)
                    {
                        if (aid > 0) home.Drawer.FollowRecommendations(feed.catalogMedia, aid);
                        else home.Drawer.Close();
                    }
                    RefreshBiliHeart();
                }));
            }
            else if (socialAid > 0 && !checkedFolder && Bili.CanInteract)
                ReadHeart(version, false);
        }

        void ReadHeart(int version, bool report, Action<string> afterRead = null)
        {
            checkedFolder = readingHeart = true;
            RefreshBiliHeart();
            home.Network.StartCoroutine(Bili.ReadAccountFavorite(socialAid, (result, error) =>
            {
                if (!SocialCurrent(version)) return;
                readingHeart = false;
                accountFavorite = result;
                heartError = error;
                RefreshBiliHeart();
                if (report) Feedback(error ?? (result.Selected ? "已在 B站默认收藏夹" : "尚未加入 B站默认收藏夹"), 2.5f);
                afterRead?.Invoke(error);
            }));
        }

        void RefreshBiliHeart()
        {
            RefreshCommentsButtonLabel();
            RefreshCommentsButtonSelection();
            SetCommentsVisible(home && socialAid > 0 && player && !player.IsPanoMode.Value);
            bool ready = home && socialAid > 0 && !writingHeart && !readingHeart;
            favorite.interactable = ready;
            if (!favoriteIcon) return;
            bool saved = accountFavorite.Selected && Bili.AuthVersion == authVersion && Bili.Mid == account;
            favoriteIcon.sprite = saved ? view.LikeSprite : view.DislikeSprite;
            favoriteIcon.color = new Color(1f, 1f, 1f, ready && accountFavorite.Folder > 0 ? 1f : .48f);
        }

        string HeartHint()
        {
            if (writingHeart || readingHeart) return "正在同步 B站收藏…";
            if (socialAid <= 0) return "当前片源不支持稿件收藏";
            if (!Bili.CanInteract) return LoginRequiredHint;
            if (heartError != null) return "点击重查 B站收藏";
            return accountFavorite.Selected ? "移出B站收藏" : "B站收藏·长按三连";
        }

        const string LoginRequiredHint = "请先登录 B站";
        void ClickBiliHeart()
        {
            int version = socialVersion;
            if (!SocialCurrent(version) || socialAid <= 0 || writingHeart || readingHeart) return;
            if (!Bili.CanInteract)
            {
                heartPress.Cancel();
                Feedback(BilibiliClient.LoginRequired, 3f);
                return;
            }
            var action = heartPress.Click();
            if (action == BilibiliHeartPress.Choice.Cancel) return;
            bool triple = action == BilibiliHeartPress.Choice.Triple;
            if (!triple && accountFavorite.Folder == 0) { ReadHeart(version, true); return; }
            SubmitHeart(version, triple);
        }

        void SubmitHeart(int version, bool triple, Action<string, bool> result = null)
        {
            writingHeart = true;
            RefreshBiliHeart();
            Feedback(triple ? "正在提交三连…" : "正在同步 B站收藏…", 3f);
            long mid = account;
            int auth = authVersion;
            home.Network.StartCoroutine(Bili.ChangeAccountFavorite(socialAid, accountFavorite, triple, (message, confirmed) =>
            {
                if (home && mid == Bili.Mid && auth == Bili.AuthVersion) home.InvalidateAccountFavorites();
                if (!SocialCurrent(version)) return;
                writingHeart = false;
                if (result == null) Feedback(message, 3.5f);
                else result(message, confirmed);
                if (!confirmed || triple)
                {
                    ReadHeart(version, false);
                    return;
                }
                accountFavorite = new BilibiliClient.AccountFavorite(accountFavorite.Folder, !accountFavorite.Selected);
                RefreshBiliHeart();
            }));
        }
    }
}
