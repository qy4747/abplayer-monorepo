using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;
using Comment = ABPlayer.BilibiliClient.Comment;

namespace ABPlayer
{
    public sealed partial class CatalogDetailDrawer
    {
        long commentAid;
        int pageRequest;
        bool newest, sending;
        ScrollRect commentScroll, introScroll;
        RectTransform discussion;
        Button commentsTab, introTab;
        TMP_InputField composer;
        TMP_Text pageLabel, listHint, composerLabel, sendHint;
        Button prevPage, nextPage, sort, send, cancelReply, returnToList;
        Comment thread, replyTo;
        readonly List<string> pages = new();
        readonly List<string> threadPages = new();
        List<string> ActivePages => thread == null ? pages : threadPages;
        string nextCursor;
        float listPosition;
        internal bool CommentsOpen => commentAid > 0;

        internal void OpenComments(CatalogMedia media, long aid)
        {
            if (media?.Source != "bilibili" || aid <= 0) return;
            Close();
            version++;
            current = media;
            commentAid = aid;
            detail = similar = previews = null;
            similarScroll = tagScroll = null;
            similarList = null;
            retryConnection.gameObject.SetActive(false);
            Clear(sheet);
            PresentDrawer();
            BuildComments();
            pages.Add("");
            LoadComments();
        }

        void ClearComments()
        {
            commentAid = 0;
            pageRequest++;
            if (composer) composer.DeactivateInputField();
            composer = null;
            commentScroll = introScroll = null;
            discussion = null;
            commentsTab = introTab = null;
            thread = replyTo = null;
            newest = sending = false;
            pages.Clear();
            threadPages.Clear();
            Clear(sheet);
        }

        bool DismissCommentStep()
        {
            if (composer && composer.isFocused) { composer.DeactivateInputField(); return true; }
            if (introScroll && introScroll.gameObject.activeSelf) { ShowIntro(false); return true; }
            if (thread == null) return false;
            LeaveThread();
            return true;
        }

        internal void ScrollComments(float delta)
        {
            var scroll = introScroll && introScroll.gameObject.activeSelf ? introScroll : commentScroll;
            if (!scroll || !scroll.content || composer.isFocused) return;
            var content = scroll.content;
            float limit = Mathf.Max(0, content.rect.height - scroll.viewport.rect.height);
            content.anchoredPosition = new Vector2(0, Mathf.Clamp(content.anchoredPosition.y + delta, 0, limit));
        }

        ScrollRect Reader(RectTransform parent, string name, float width, float height)
        {
            var viewport = Rect(parent, name + " viewport");
            Box(viewport, 32, 94, width, height);
            Surface(viewport, Color.clear, true);
            viewport.gameObject.AddComponent<RectMask2D>().softness = new Vector2Int(0, 10);
            var scroll = viewport.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.viewport = viewport;
            scroll.content = Rect(viewport, name);
            Box(scroll.content, 0, 0, width, 0);
            return scroll;
        }

        void ShowIntro(bool show)
        {
            if (!CommentsOpen) return;
            if (show && !introScroll)
            {
                float width = commentScroll.content.sizeDelta.x;
                introScroll = Reader(sheet, "Introduction", width, Style.drawerSize.y - 124);
                float y = 8f;
                void Line(string name, string value, int size, Color ink, bool bold = false)
                {
                    var text = PanelText(introScroll.content, name, value, size, ink);
                    text.richText = false;
                    text.textWrappingMode = TextWrappingModes.Normal;
                    text.alignment = TextAlignmentOptions.TopLeft;
                    if (bold) text.fontStyle = FontStyles.Bold;
                    float height = Mathf.Ceil(text.GetPreferredValues(value, width - 24, 100000).y) + 8;
                    Box(text.rectTransform, 4, y, width - 24, height);
                    y += height + 16;
                }
                Line("Intro title", current.Title ?? "", 29, Style.ink, true);
                if (!string.IsNullOrWhiteSpace(current.Author))
                    Line("Intro author", current.Author, 21, Style.muted);
                string description = current.BilibiliDescription?.Trim();
                Line("Intro body", string.IsNullOrEmpty(description) || description == "-" ? "暂无简介" : description, 24, Style.ink);
                introScroll.content.sizeDelta = new Vector2(width, y);
            }
            discussion.gameObject.SetActive(!show);
            if (introScroll) introScroll.gameObject.SetActive(show);
            SetPillSelected(commentsTab, !show);
            SetPillSelected(introTab, show);
        }

        void BuildComments()
        {
            float w = Style.drawerSize.x, h = Style.drawerSize.y;
            float split = Mathf.Round(w * .65f), right = split + 32f, width = w - right - 32f;
            // Keep text readable over bright, moving video without changing the library drawer.
            var shade = Rect(sheet, "Comment contrast");
            Stretch(shade);
            Surface(shade, new Color(.055f, .055f, .08f, .62f), false, Style.panelSprite);
            discussion = Rect(sheet, "Discussion");
            Stretch(discussion);
            Button ActionButton(string label, System.Action action, float x, float y, float size, bool active = false,
                bool listOnly = false)
            {
                var b = PillButton(listOnly ? discussion : sheet, label, action, Style, active, false, 20);
                Box((RectTransform)b.transform, x, y, size, 52f);
                return b;
            }
            commentsTab = ActionButton("评论", () => ShowIntro(false), 32, 23, 108, true);
            introTab = ActionButton("简介", () => ShowIntro(true), 152, 23, 108);
            sort = ActionButton("最热", () =>
            {
                newest = !newest;
                sort.GetComponentInChildren<TMP_Text>().text = newest ? "最新" : "最热";
                pages.Clear();
                pages.Add("");
                LoadComments();
            }, 292, 23, 104, listOnly: true);
            returnToList = ActionButton("返回评论", LeaveThread, 292, 23, 144, listOnly: true);
            ActionButton("刷新", () => LoadComments(), split - 138, 23, 106, listOnly: true);
            listHint = PanelText(discussion, "Comments status", "", 20, Style.muted);
            Box(listHint.rectTransform, 454, 24, split - 610, 50);

            commentScroll = Reader(discussion, "Comments", split - 64, h - 194);
            pageLabel = PanelText(discussion, "Comment page", "", 20, Style.muted, true);
            Box(pageLabel.rectTransform, split * .5f - 60, h - 78, 120, 52);
            prevPage = ActionButton("上一页", () =>
            {
                if (ActivePages.Count <= 1) return;
                ActivePages.RemoveAt(ActivePages.Count - 1);
                LoadComments();
            }, split * .5f - 212, h - 78, 132, listOnly: true);
            nextPage = ActionButton("下一页", () =>
            {
                if (string.IsNullOrEmpty(nextCursor)) return;
                ActivePages.Add(nextCursor);
                LoadComments();
            }, split * .5f + 80, h - 78, 132, listOnly: true);

            var divider = Rect(sheet, "Composer divider");
            Box(divider, split, 28, 2, h - 56);
            Surface(divider, new Color(1, 1, 1, .15f), false);
            var video = PanelText(sheet, "Comment video", current.Title ?? "", 23, Style.ink);
            video.fontStyle = FontStyles.Bold;
            Box(video.rectTransform, right, 22, width - 120, 46);
            var account = home.Repository.Bilibili;
            var byline = PanelText(sheet, "Comment account",
                account.CanInteract ? "发布账号  " + account.UserName : BilibiliClient.LoginRequired, 19, Style.muted);
            Box(byline.rectTransform, right, 78, width, 40);
            composerLabel = PanelText(sheet, "Reply recipient", "发表评论", 23, Style.ink);
            Box(composerLabel.rectTransform, right, 148, width - 128, 52);
            cancelReply = ActionButton("取消回复", () => SetReply(null), w - 156, 148, 124);
            cancelReply.gameObject.SetActive(false);
            composer = Input(sheet, "", "写下你的评论", Style, null);
            composer.name = "评论输入";
            composer.GetComponentInChildren<Button>(true).gameObject.SetActive(false);
            composer.characterLimit = 1000;
            composer.lineType = TMP_InputField.LineType.MultiLineNewline;
            composer.shouldHideSoftKeyboard = false;
            Box((RectTransform)composer.transform, right, 220, width, h - 426);
            if (composer.targetGraphic is Image background)
            {
                background.sprite = Style.Pill;
                background.type = Image.Type.Sliced;
                var shape = background.GetComponent<PillShape>() ?? background.gameObject.AddComponent<PillShape>();
                shape.Bind(background, 18);
            }
            Stretch(composer.textViewport);
            composer.textViewport.offsetMin = new Vector2(20, 16);
            composer.textViewport.offsetMax = new Vector2(-20, -16);
            foreach (var text in new[] { composer.textComponent, (TMP_Text)composer.placeholder })
            {
                text.textWrappingMode = TextWrappingModes.Normal;
                text.fontSize = 22;
                text.alignment = TextAlignmentOptions.TopLeft;
                text.richText = false;
            }
            sendHint = PanelText(sheet, "Comment result", "", 19, Style.muted);
            sendHint.textWrappingMode = TextWrappingModes.Normal;
            Box(sendHint.rectTransform, right, h - 194, width, 80);
            send = ActionButton("发送", SubmitComment, right, h - 92, width, true);
            send.name = "发送评论";
            composer.interactable = account.CanInteract;
            composer.onValueChanged.AddListener(_ =>
            {
                if (!sending) sendHint.text = "";
                UpdateSend();
            });
            UpdateSend();
            persistentClose.transform.SetAsLastSibling();
        }

        void LoadComments(float scroll = 0)
        {
            int request = ++pageRequest;
            nextCursor = null;
            var content = commentScroll.content;
            Clear(content);
            commentScroll.StopMovement();
            content.anchoredPosition = Vector2.zero;
            content.sizeDelta = new Vector2(content.sizeDelta.x, 0);
            prevPage.interactable = ActivePages.Count > 1;
            nextPage.interactable = false;
            pageLabel.text = "第 " + ActivePages.Count + " 页";
            returnToList.gameObject.SetActive(thread != null);
            sort.gameObject.SetActive(thread == null);
            listHint.text = "正在加载…";
            long root = thread?.Id ?? 0;
            string cursor = ActivePages[ActivePages.Count - 1];
            home.Network.StartCoroutine(home.Repository.Bilibili.Comments(commentAid, root, cursor, newest, page =>
            {
                if (!this || request != pageRequest || !CommentsOpen) return;
                nextCursor = page.Next;
                nextPage.interactable = !string.IsNullOrEmpty(nextCursor);
                listHint.text = page.Error ?? (page.Items.Count == 0 ? "暂无评论" : thread == null ? "" : "楼中楼回复");
                float y = 0;
                if (thread != null) y = CommentRow(thread, y, true);
                foreach (var item in page.Items) y = CommentRow(item, y, false);
                content.sizeDelta = new Vector2(content.sizeDelta.x, y);
                if (scroll > 0) content.anchoredPosition = new Vector2(0,
                    Mathf.Min(scroll, Mathf.Max(0, y - commentScroll.viewport.rect.height)));
            }));
        }

        float CommentRow(Comment item, float y, bool original)
        {
            var parent = commentScroll.content;
            float width = parent.sizeDelta.x;
            float left = thread != null && !original ? 40 : 4;
            var name = PanelText(parent, "Comment author", (original ? "原评论  " : "") + item.Name, 20, Style.muted);
            Box(name.rectTransform, left, y + 8, width - left - 346, 46);
            var likes = PanelText(parent, "Likes", item.Likes + " 赞", 18, Style.muted, true);
            Box(likes.rectTransform, width - 336, y + 8, 100, 46);
            if (thread == null && item.Replies > 0)
            {
                var replies = PillButton(parent, item.Replies + " 条回复", () =>
                {
                    listPosition = parent.anchoredPosition.y;
                    thread = item;
                    threadPages.Clear();
                    threadPages.Add("");
                    LoadComments();
                }, Style, false, false, 18);
                Box((RectTransform)replies.transform, width - 232, y + 8, 130, 46);
            }
            var reply = PillButton(parent, "回复", () => SetReply(item), Style, false, false, 19);
            reply.name = "Reply " + item.Id;
            Box((RectTransform)reply.transform, width - 92, y + 8, 90, 46);
            var body = PanelText(parent, "Comment " + item.Id, item.Body, 23, Style.ink);
            body.textWrappingMode = TextWrappingModes.Normal;
            body.alignment = TextAlignmentOptions.TopLeft;
            float available = width - left - 16;
            float height = Mathf.Ceil(body.GetPreferredValues(item.Body, available, 100000).y) + 8f;
            Box(body.rectTransform, left, y + 62, available, height);
            float bottom = y + height + 82;
            var divider = Rect(parent, "Separator");
            Box(divider, left, bottom, width - left, 1.5f);
            Surface(divider, new Color(1, 1, 1, .13f), false);
            return bottom + 10;
        }

        void LeaveThread()
        {
            thread = null;
            if (!sending && string.IsNullOrWhiteSpace(composer.text)) SetReply(null);
            LoadComments(listPosition);
        }

        void SetReply(Comment target)
        {
            if (sending) return;
            if (!home.Repository.Bilibili.CanInteract) { sendHint.text = BilibiliClient.LoginRequired; return; }
            replyTo = target;
            composerLabel.text = target == null ? "发表评论" : "回复 " + target.Name;
            cancelReply.gameObject.SetActive(target != null);
            sendHint.text = "";
            if (target != null) composer.ActivateInputField();
        }

        void UpdateSend()
        {
            send.interactable = !sending && home.Repository.Bilibili.CanInteract && !string.IsNullOrWhiteSpace(composer.text);
            cancelReply.interactable = !sending;
        }

        void SubmitComment()
        {
            if (sending || !send.interactable || !CommentsOpen) return;
            int generation = version;
            sending = true;
            composer.DeactivateInputField();
            composer.interactable = false;
            UpdateSend();
            sendHint.text = "正在发送…";
            home.Network.StartCoroutine(home.Repository.Bilibili.SendComment(commentAid, replyTo, composer.text, error =>
            {
                if (!this || generation != version || !CommentsOpen) return;
                sending = false;
                composer.interactable = home.Repository.Bilibili.CanInteract;
                if (error == null)
                {
                    composer.SetTextWithoutNotify("");
                    SetReply(null);
                    LoadComments();
                }
                sendHint.text = error ?? "已发送，展示以 B站审核结果为准";
                UpdateSend();
            }));
        }
    }
}
