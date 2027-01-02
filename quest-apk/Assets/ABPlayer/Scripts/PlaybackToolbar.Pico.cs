#if ABPLAYER_PICO
using UnityEngine;

namespace ABPlayer
{
    internal sealed partial class PlaybackToolbar
    {
        readonly PicoEnhancementPulse pulse;
        const float ToolGap = 12f;
        internal const float StandardDepthRight = FavoriteRight + 6 * (iconSize + ToolGap) + formatWidth + 2 * ToolGap;

        long likedAid, likedBy;

        internal void ReactWithHand(HandAction action, Vector3 tip)
        {
            if (action != HandAction.Like && action != HandAction.Collect) return;
            var item = feed;
            var media = item?.catalogMedia;
            if (!home || !manager || !view || !player || media == null || repository == null) return;
            int part = manager.PlaybackPartGeneration;
            bool Current() => home && view && manager && manager.PlaybackPartGeneration == part &&
                ReferenceEquals(manager.CurrentPlayingFeed, item) && ReferenceEquals(feed, item) &&
                manager.HasCurrentFrame && !manager.IsSwitching && !manager.IsCalibrationDemoActive &&
                PlayerApp.GetViewModel()?.SettingsOverlayOpen.Value != true &&
                PlaybackControlsController.Instance?.IsHandLocked != true && GlobalHandGestures.Enabled;
            if (!Current()) return;
            bool collect = action == HandAction.Collect;
            var session = manager.ActiveSourceDescriptor?.Douyin;
            var panel = session == null ? null : UIController.GetInstance()?.DouyinActions;
            void Result(string message, bool success)
            {
                if (!Current() || session != manager.ActiveSourceDescriptor?.Douyin) return;
                if (success && string.IsNullOrEmpty(message)) message = collect ? "已收藏" : "已点赞";
                var target = panel?.ReactionTarget(session, collect, message);
                if (!target)
                {
                    Feedback(message, 2f, peekInImmersive: true);
                    if (collect && session == null && favoriteIcon && !player.IsPanoMode.Value)
                        target = favoriteIcon.rectTransform;
                }
                if (success) PicoReactionFlight.Launch(manager, tip, target, collect);
            }
            if (session != null)
            {
                if (panel == null || !ReferenceEquals(manager.ActiveSourceDescriptor, player.ActiveDescriptor)) return;
                if (collect ? session.Collected : session.Liked) Result(collect ? "已收藏" : "已点赞", false);
                else panel.Change(home, session, media, collect ? "collect" : "like", Result);
                return;
            }
            if (media.ExternalModeId == "douyin") { Result("当前抖音视频暂不支持互动", false); return; }
            if (BiliFeed)
            {
                if (item.sourceDescriptor?.IsBilibiliLive == true || BilibiliClient.LiveRoomId(media.Uri) > 0)
                { Result("直播不支持稿件互动", false); return; }
                if (!SocialCurrent(socialVersion)) UpdateSocial();
                int version = socialVersion;
                if (!SocialCurrent(version) || socialAid <= 0) { Result("当前视频暂不支持互动", false); return; }
                if (!Bili.CanInteract) { Result(BilibiliClient.LoginRequired, false); return; }
                if (writingHeart || (collect && readingHeart)) { Result("正在同步，请稍后再试", false); return; }
                if (!collect)
                {
                    if (likedAid == socialAid && likedBy == account) { Result("已点赞", false); return; }
                    writingHeart = true;
                    RefreshBiliHeart();
                    home.Network.StartCoroutine(Bili.LikeVideo(socialAid, (message, success) =>
                    {
                        if (!SocialCurrent(version)) return;
                        writingHeart = false;
                        if (success) { likedAid = socialAid; likedBy = account; }
                        RefreshBiliHeart();
                        Result(message, success);
                    }));
                    return;
                }
                // A hand can only add to the default folder. Never enter the press / triple path.
                void Collect(string error)
                {
                    if (!Current() || !SocialCurrent(version)) return;
                    if (error != null || accountFavorite.Folder <= 0) Result(error ?? "请先刷新收藏状态", false);
                    else if (accountFavorite.Selected) Result("已在 B站默认收藏夹", false);
                    else SubmitHeart(version, false, Result);
                }
                if (accountFavorite.Folder > 0) Collect(null);
                else ReadHeart(version, false, Collect);
                return;
            }
            if (!collect) { Result("当前片源不支持点赞", false); return; }
            if (!favorite.gameObject.activeSelf || media.IsPcLocalSource) { Result("当前片源不支持收藏", false); return; }
            if (repository.Busy(media)) { Result("正在同步，请稍后再试", false); return; }
            if (repository.IsFavorite(media)) { Result("已收藏", false); return; }
            home.ToggleFavorite(media, message => Result(message, repository.IsFavorite(media)));
        }

        float LayoutPicoControls(bool showFavorite, bool showFormat, bool showDepth, bool showPart)
        {
            float edge = FavoriteRight - iconSize / 2;
            float gap = ToolGap;
            void Icon(RectTransform rect)
            {
                rect.anchoredPosition = new Vector2(-(edge + iconSize / 2), 0);
                edge += iconSize + gap;
            }
            void Pill(RectTransform rect, float width)
            {
                rect.anchoredPosition = new Vector2(-edge, 0);
                rect.sizeDelta = new Vector2(width, 40);
                edge += width + gap;
            }

            if (showFavorite) Icon(favoriteRect);
            Icon(playRect);
            Icon(brightnessRect);
            RightBox(dividerRect, edge, 17, 1.5f, 24);
            edge += ToolGap;

            // Leave room for the title even with a reply count and a part selector.
            bool compact = showPart && showDepth && showFavorite;
            if (compact) gap = 6f;
            Icon(danmakuRect);
            Icon(subtitleRect);
            Icon(toneRect);
            if (showFormat) Pill(formatRect, compact ? 96f : formatWidth);
            if (showDepth) Icon(depthRect);
            if (showPart) Pill(partRect, compact ? 78f : partWidth);
            return edge - gap;
        }
    }
}
#endif
