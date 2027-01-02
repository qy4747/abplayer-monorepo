#if ABPLAYER_PICO
using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    internal sealed class DouyinPlayback : IDisposable
    {
        const float Width = 720, Height = 1152;
        static readonly Color Red = new(1f, .16f, .34f);
        static readonly Color Shade = new(.04f, .04f, .06f, .68f);
        readonly UIController ui;
        FloatingOverlayHost host;
        CatalogHomeView home;
        CatalogMedia media;
        DouyinSession session;
        DouyinSession writing;
        TMP_Text author, title, likeCount, collectCount, commentCount, follow, play, toast;
        RawImage portrait;
        Graphic heart, star;
        RectTransform rail;
        float clearAt;

        internal DouyinPlayback(UIController owner) => ui = owner;
        internal bool Visible => host?.IsOpen == true && host.RayInteractable.enabled;

        internal void Update(CatalogHomeView catalog, MyVulkanSurfacePlugin player, bool immersive)
        {
            var manager = PlayerApp.GetVideoPlayerManager();
            var source = manager?.ActiveSourceDescriptor;
            var item = manager?.CurrentPlayingFeed?.catalogMedia;
            var screen = Relighted.GetScreenTransform();
            bool ready = source?.Douyin != null && item != null &&
                ((source.Douyin == session && item == media) || source.ContentKey == item.CanonicalKey) &&
                ReferenceEquals(source, player.ActiveDescriptor) && player.HasFrame && !manager.IsSwitching &&
                !manager.HasTerminalPlaybackError && screen && screen.gameObject.activeInHierarchy &&
                catalog.Network.ExternalClient.IsCurrent(source.Douyin);
            if (!immersive) host?.HideDirect();
            if (!ready)
            {
                // Keep the same swapchain through a flick, with no stale targets or text.
                if (Visible) { host.RayInteractable.enabled = false; host.FrontAlpha.alpha = 0; }
                if (session != null && (!catalog.Network.ExternalClient.IsCurrent(session) ||
                    (manager && !manager.IsSwitching && (manager.HasTerminalPlaybackError ||
                     (player.HasFrame && source != null && source.Douyin == null))))) Close();
                return;
            }
            if (!immersive && host == null) return;
            home = catalog;
            if (host == null) Build();
            if (session != source.Douyin || media != item)
            {
                bool changed = session?.Id != source.Douyin.Id || session?.Version != source.Douyin.Version;
                session = source.Douyin;
                media = item;
                author.text = "@" + (string.IsNullOrEmpty(source.Author) ? media.ExternalRawAuthor : source.Author);
                title.text = string.IsNullOrEmpty(source.Title) ? media.Title : source.Title;
                home.Network.BindCover(portrait, source.AuthorAvatarUrl, home.Style.cardTemplate.Avatar.texture as Texture2D);
                ShowMessage("");
                Refresh();
                if (changed && home.Drawer.ExternalCommentsOpen) BindComments();
            }
            if (home.Drawer.WantsComments(true) && !player.IsPanoMode.Value) BindComments();
            if (!immersive) return;
            if (!host.IsOpen)
            {
                FloatingOverlayHost.ReleaseAllWarmLayers();
                host.ShowDirect();
            }
            host.RayInteractable.enabled = true;
            host.FrontAlpha.alpha = 1;
            if (clearAt > 0 && Time.unscaledTime >= clearAt) ShowMessage("");
            string state = player.IsPlaying.Value ? "暂停" : "继续";
            if (play.text != state) play.text = state;
            var size = screen.lossyScale;
            float w = Mathf.Abs(size.x), h = Mathf.Abs(size.y);
            float scale = Mathf.Min(w / (Width * .001f), h / (Height * .001f));
            if (scale <= .0001f) return;
            LayoutWidth(Mathf.Max(Width, Mathf.Round(w / (.001f * scale))));
            var pos = screen.position - screen.up * ((h - Height * .001f * scale) * .5f) - screen.forward * (.022f * scale);
            var eye = ScreenCurvature.ResolveEyeTransform();
            if (eye && ScreenCurvatureRules.ResolveFarPopupPlacement(Vector3.Distance(eye.position, pos), scale,
                out float distance, out float smaller))
            {
                pos = eye.position + (pos - eye.position).normalized * distance;
                scale = smaller;
            }
            host.SetPose(pos, screen.rotation, scale / (host.Root.parent ? host.Root.parent.lossyScale.x : 1f));
        }

        void LayoutWidth(float width)
        {
            // Keep the swapchain fixed. The caption follows the left edge even on landscape clips.
            if (host.Front.sizeDelta.x == width && host.HitCollider.center.x > 0) return;
            host.Front.sizeDelta = new Vector2(width, Height);
            Box(rail, width - 128, 270, 112, 856);
            host.HitCollider.center = new Vector3((width * .5f - 72) * .001f, -.122f, 0);
        }

        void Build()
        {
            var style = home.Style;
            var size = new Vector2(Width, Height);
            host = new FloatingOverlayHost("Douyin playback", "Actions", size, new Vector2(1440, Height), 18, OverlayCaptureLayers.Douyin,
                style, FloatingOverlayHost.ResolveSharedUiParent(home, null), null, compositionDepth: -4,
                maxTextureSize: 960, withFrostedBackground: false);
            host.SetRenderInterval(2);
            var front = host.Front;
            rail = Rect(front, "抖音互动");
            LayoutWidth(Width);
            var social = Rect(rail, "Social");
            Box(social, 0, 94, 112, 566);
            RoundedSurface(social, Shade, 56, false);
            var transport = Rect(rail, "Transport");
            Box(transport, 0, 672, 112, 164);
            RoundedSurface(transport, Shade, 52, false);
            var back = Rect(rail, "Back");
            Box(back, 0, 5, 112, 84);
            RoundedSurface(back, Shade, 42, false);
            // Only the rail intercepts a ray. The caption and transparent centre pass swipes to the video.
            host.HitCollider.size = new Vector3(.112f, .856f, .00001f);

            TMP_Text Button(string name, float y, float height, Action click)
            {
                var button = PillButton(rail, name, click, style, false, true, 23);
                Box((RectTransform)button.transform, 4, y, 104, height);
                var label = button.GetComponentInChildren<TMP_Text>();
                if (height > 100) Box(label.rectTransform, 0, height - 48, 104, 42);
                return label;
            }
            Button("返回", 10, 78, () => PlayerApp.GetViewModel()?.NavigateBack());
            var profile = Button("作者", 92, 90, () =>
            {
                if (!Current) return;
                if (home.CanOpenExternalAuthor(media)) home.OpenExternalAuthor(media);
                else ShowMessage("这个作者暂时没有可打开的主页");
            });
            profile.enabled = false;
            follow = Button("关注", 182, 64, () => Toggle("follow"));
            portrait = Rect(profile.transform.parent, "Avatar").gameObject.AddComponent<RawImage>();
            Box(portrait.rectTransform, 16, 14, 72, 72);
            portrait.material = style.cardTemplate.Avatar.material;
            portrait.raycastTarget = false;

            likeCount = Button("点赞", 248, 128, () => Toggle("like"));
            heart = Icon(likeCount, false);
            commentCount = Button("评论", 384, 128, Comments);
            var bubble = Rect(commentCount.transform.parent, "Bubble");
            Box(bubble, 23, 20, 58, 46);
            RoundedSurface(bubble, Color.white, 21, false);
            for (int i = 0; i < 3; i++)
            {
                var dot = Rect(bubble, "Dot");
                Box(dot, 11 + i * 14, 19, 8, 8);
                Surface(dot, Shade, false, style.circleSprite);
            }
            collectCount = Button("收藏", 520, 128, () => Toggle("collect"));
            star = Icon(collectCount, true);
            play = Button("暂停", 672, 78, () => PlayerApp.GetVideoPlayerManager()?.TogglePlayPause());
            Button("更多", 760, 78, () => ui.ExitImmersiveUIMode());

            var info = Rect(front, "Description");
            Box(info, 16, 966, 554, 160);
            RoundedSurface(info, new Color(.04f, .04f, .06f, .52f), 32, false);
            author = Text(info, "Author", "", 27, Color.white);
            author.fontStyle = FontStyles.Bold;
            Box(author.rectTransform, 22, 8, 510, 50);
            title = Text(info, "Title", "", 24, Color.white);
            title.textWrappingMode = TextWrappingModes.Normal;
            title.alignment = TextAlignmentOptions.TopLeft;
            title.maxVisibleLines = 2;
            Box(title.rectTransform, 22, 62, 510, 86);
            var notice = Rect(front, "Result");
            Box(notice, 16, 825, 554, 124);
            RoundedSurface(notice, new Color(.04f, .04f, .06f, .94f), 28, false);
            toast = Text(notice, "Message", "", 23, Color.white, true);
            toast.textWrappingMode = TextWrappingModes.Normal;
            Box(toast.rectTransform, 20, 6, 514, 112);
        }

        static Graphic Icon(TMP_Text label, bool favorite)
        {
            var rect = Rect(label.transform.parent, favorite ? "Star" : "Heart");
            Box(rect, 22, 12, 60, 60);
            var icon = rect.gameObject.AddComponent<DouyinGlyph>();
            icon.Star = favorite;
            icon.raycastTarget = false;
            return icon;
        }

#if UNITY_EDITOR
        internal static void CheckControls(CatalogHomeView catalog, DouyinSession video)
        {
            var panel = new DouyinPlayback(null) { home = catalog, session = video };
            try
            {
                panel.Build();
                panel.Refresh();
                var buttons = panel.host.Front.GetComponentsInChildren<Button>(true);
                var hit = panel.host.HitCollider;
                if (buttons.Length != 8 || !panel.heart.canvasRenderer || !panel.star.canvasRenderer ||
                    hit.center.x - hit.size.x / 2 < .20f || panel.likeCount.text != "13" ||
                    panel.follow.text != "已关注" || !panel.host.Overlay.releaseOnDisable)
                    throw new InvalidOperationException("Douyin rail interrupted video gestures or lost actions");
                foreach (float width in new[] { 720f, 2048f, 1536f, 720f })
                {
                    panel.LayoutWidth(width);
                    if (hit.center.x - hit.size.x / 2 < .20f || !Mathf.Approximately(panel.host.Front.sizeDelta.x, width))
                        throw new InvalidOperationException("Douyin layout blocks swipe");
                    foreach (var button in buttons)
                    {
                        var rect = (RectTransform)button.transform;
                        var center = hit.transform.InverseTransformPoint(rect.TransformPoint(rect.rect.center));
                        if (Mathf.Abs(center.x - hit.center.x) > hit.size.x * .5f ||
                            Mathf.Abs(center.y - hit.center.y) > hit.size.y * .5f || rect.rect.height < 64)
                            throw new InvalidOperationException("Douyin button outside action rail: " + button.name);
                    }
                }
            }
            finally { if (panel.host != null) UnityEngine.Object.DestroyImmediate(panel.host.Root.gameObject); }
        }
#endif

        void Refresh()
        {
            heart.color = session.Liked ? Red : Color.white;
            star.color = session.Collected ? new Color(1f, .79f, .13f) : Color.white;
            likeCount.text = session.Likes > 0 ? BilibiliStatsRules.FormatCount(session.Likes) : "点赞";
            collectCount.text = session.Favorites > 0 ? BilibiliStatsRules.FormatCount(session.Favorites) : "收藏";
            commentCount.text = session.Comments > 0 ? BilibiliStatsRules.FormatCount(session.Comments) : "评论";
            follow.text = session.Followed ? "已关注" : "+ 关注";
            follow.color = session.Followed ? Color.white : new Color(1, .44f, .55f);
        }

        void ShowMessage(string text)
        {
            toast.text = text;
            toast.transform.parent.gameObject.SetActive(!string.IsNullOrEmpty(text));
            clearAt = string.IsNullOrEmpty(text) ? 0 : Time.unscaledTime + 3;
        }

        bool Current => Visible && session != null &&
            PlayerApp.GetVideoPlayerManager()?.ActiveSourceDescriptor?.Douyin == session &&
            PlayerApp.GetVideoPlayerManager()?.CurrentPlayingFeed?.catalogMedia == media;

        void Toggle(string action)
        {
            if (!Current) return;
            ShowMessage("正在提交…");
            var requested = session;
            Change(home, requested, media, action, (message, _) =>
            {
                if (requested == session && toast) ShowMessage(message);
            });
        }

        internal RectTransform ReactionTarget(DouyinSession requested, bool collect, string message)
        {
            if (requested != session || !Current) return null;
            ShowMessage(message);
            return (collect ? star : heart).rectTransform;
        }

        internal void Change(CatalogHomeView catalog, DouyinSession requested, CatalogMedia video, string action,
            Action<string, bool> done)
        {
            if (writing != null) { done("上一项操作正在提交", false); return; }
            writing = requested;
            var client = catalog.Network.ExternalClient;
            catalog.Network.StartCoroutine(client.ToggleDouyin(requested, action, error =>
            {
                writing = null;
                if (string.IsNullOrEmpty(error) && action == "like" && client.GetMeta(video) is { } meta)
                    meta.DouyinLikes = requested.Likes;
                if (session == requested && host != null && host.Front)
                {
                    Refresh();
                    if (string.IsNullOrEmpty(error)) Haptics.Click();
                }
                done(error, string.IsNullOrEmpty(error));
            }));
        }

        void Comments()
        {
            if (!Current) return;
            if (home.Drawer.CommentsOpen) { home.Drawer.CloseByUser(); return; }
            BindComments();
        }

        void BindComments()
        {
            var requested = session;
            var client = home.Network.ExternalClient;
            home.Drawer.OpenComments(media, 0, (cursor, done) => client.DouyinComments(requested, cursor, done));
        }

        internal void Close()
        {
            if (host == null || session == null) return;
            if (home && home.Drawer && home.Drawer.ExternalCommentsOpen) home.Drawer.Close();
            host.HideDirect();
            session = null;
            media = null;
        }

        public void Dispose()
        {
            Close();
            host?.Dispose();
            host = null;
        }
    }
}
#endif
