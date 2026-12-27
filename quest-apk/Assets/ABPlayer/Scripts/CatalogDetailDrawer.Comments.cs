using System.Collections.Generic;
using ABPlayer.Interaction;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;
using Comment = ABPlayer.BilibiliClient.Comment;

namespace ABPlayer
{
    internal sealed class CommentDragHandle : MonoBehaviour,
        IPointerDownHandler, IPointerUpHandler, IPointerEnterHandler, IPointerExitHandler
    {
        CatalogDetailDrawer drawer;
        bool visualFeedback;

        internal void Bind(CatalogDetailDrawer owner, bool withVisualFeedback)
        {
            drawer = owner;
            visualFeedback = withVisualFeedback;
        }

        public void OnPointerDown(PointerEventData eventData) => drawer?.BeginCommentDrag();
        public void OnPointerUp(PointerEventData eventData) => drawer?.StopCommentDrag();
        public void OnPointerEnter(PointerEventData eventData) { if (visualFeedback) drawer?.SetCommentDragHover(true); }
        public void OnPointerExit(PointerEventData eventData) { if (visualFeedback) drawer?.SetCommentDragHover(false); }
    }

    public sealed partial class CatalogDetailDrawer
    {
        const float CommentDragGain = 3.5f;
        const float CommentDepthLeverage = 2.0f;
        const float CommentMinGainDistance = 0.6f;
        const float CommentMinDistance = 0.45f;
        const float CommentDragLerpSpeed = 12f;
        const float CommentHorizontalAlignedAngle = 6.0f;
        const float CommentHorizontalBlendAngle = 14.0f;
        const float CommentThumbstickDeadzone = 0.12f;
        const float CommentThumbstickMinSpeed = 1.4f;
        const float CommentThumbstickMaxSpeed = 4.5f;
        const float CommentThumbstickSpeedScale = 2.0f;
        const float CommentDragBarHeight = 48f;
        const float CommentDragBarBottomMargin = 8f;
        // Linear frosted backdrop tint for comments (applied in MetaPassthroughFrostedUI before SDF corner clip).
        static readonly Vector4 CommentFillColor = new Vector4(.016f, .018f, .025f, .78f);
        static readonly Vector4 CommentFallbackColor = new Vector4(.014f, .016f, .024f, .96f);

        long commentAid;
        int pageRequest;
        int introStatsRevision = int.MinValue;
        bool newest, sending;
        ScrollRect commentScroll, introScroll;
        RectTransform discussion, editor;
        Button commentsTab, introTab, writeTab, resetPoseButton, sizeButton;
        Image commentDragPill;
        TMP_Text commentDragCaption;
        int commentSize = 1;
        bool hasCustomCommentPose;
        Vector3 customCommentLocalPos;
        Quaternion customCommentLocalRot = Quaternion.identity;
        bool commentDragging, commentDragHovered;
        Vector3 commentDragPrevHandPos, commentDragPrevEyePos, commentDragTargetWorldPos;
        Quaternion commentDragAxisRot = Quaternion.identity;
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
        internal bool IsCommentDragging => commentDragging;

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
            StopCommentDrag();
            commentDragHovered = false;
            commentAid = 0;
            introStatsRevision = int.MinValue;
            pageRequest++;
            if (composer) composer.DeactivateInputField();
            composer = null;
            commentScroll = introScroll = null;
            discussion = editor = null;
            commentsTab = introTab = writeTab = resetPoseButton = sizeButton = null;
            commentDragPill = null;
            commentDragCaption = null;
            drawerRoot.localScale = Vector3.one;
            if (drawerGlass) drawerGlass.ClearBackdropColors();
            SetDrawerSize(Style.drawerSize);
            thread = replyTo = null;
            newest = sending = false;
            pages.Clear();
            threadPages.Clear();
            Clear(sheet);
        }

        bool DismissCommentStep()
        {
            if (commentDragging) { StopCommentDrag(); return true; }
            if (composer && composer.isFocused) { composer.DeactivateInputField(); return true; }
            if (!discussion.gameObject.activeSelf) { ShowCommentTab(commentsTab); return true; }
            if (thread == null) return false;
            LeaveThread();
            return true;
        }

        internal void ScrollComments(float delta)
        {
            if (!CommentsOpen || commentDragging || editor.gameObject.activeSelf) return;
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

        void ShowCommentTab(Button tab)
        {
            if (!CommentsOpen) return;
            if (tab != writeTab) composer.DeactivateInputField();
            int statsRevision = current?.BilibiliStats?.Revision ?? -1;
            if (tab == introTab && (!introScroll || introStatsRevision != statsRevision))
            {
                if (introScroll)
                {
                    introScroll.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(introScroll.gameObject);
                    introScroll = null;
                }
                introStatsRevision = statsRevision;
                float width = commentScroll.content.sizeDelta.x;
                introScroll = Reader(sheet, "Introduction", width, Style.drawerSize.y - 164f);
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
                var summaryLines = BilibiliStatsRules.FormatIntroSummaryLines(current.BilibiliStats);
                for (int i = 0; i < summaryLines.Count; i++)
                    Line("Intro stats " + i, summaryLines[i], 20, i == 0 ? new Color(.94f, .96f, 1f, .95f) : Style.muted);
                if (summaryLines.Count > 0)
                {
                    var sep = Rect(introScroll.content, "Intro separator");
                    Box(sep, 4, y - 4f, width - 24, 1.5f);
                    Surface(sep, new Color(1f, 1f, 1f, .14f), false);
                    y += 14f;
                }
                string description = current.BilibiliDescription?.Trim();
                Line("Intro body", string.IsNullOrEmpty(description) || description == "-" ? "暂无简介" : description, 24, Style.ink);
                introScroll.content.sizeDelta = new Vector2(width, y);
            }
            discussion.gameObject.SetActive(tab == commentsTab);
            if (introScroll) introScroll.gameObject.SetActive(tab == introTab);
            editor.gameObject.SetActive(tab == writeTab);
            SetPillSelected(commentsTab, tab == commentsTab);
            SetPillSelected(introTab, tab == introTab);
            SetPillSelected(writeTab, tab == writeTab);
        }

        static Transform ResolveCommentEye()
        {
            var rig = CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) return rig.centerEyeAnchor;
            return Camera.main ? Camera.main.transform : null;
        }

        static Quaternion ComputeCommentFacingRotation(Vector3 eyeToPanel, Quaternion headRot)
        {
            if (eyeToPanel.sqrMagnitude < 1e-6f) return headRot;
            Vector3 horizontal = Vector3.ProjectOnPlane(eyeToPanel, Vector3.up);
            if (horizontal.sqrMagnitude <= 1e-4f)
                return PlaceOnStart.FacingRotation(eyeToPanel, headRot);
            float absPitchDeg = Mathf.Abs(Mathf.Atan2(eyeToPanel.y, horizontal.magnitude) * Mathf.Rad2Deg);
            if (absPitchDeg >= CommentHorizontalAlignedAngle + CommentHorizontalBlendAngle)
                return PlaceOnStart.FacingRotation(eyeToPanel, headRot);
            Quaternion levelRot = Quaternion.LookRotation(horizontal, Vector3.up);
            if (absPitchDeg <= CommentHorizontalAlignedAngle) return levelRot;
            float t = Mathf.Clamp01((absPitchDeg - CommentHorizontalAlignedAngle) / CommentHorizontalBlendAngle);
            float smooth = t * t * (3f - 2f * t);
            return Quaternion.Slerp(levelRot, PlaceOnStart.FacingRotation(eyeToPanel, headRot), smooth);
        }

        static float ReadCommentThumbstickY()
        {
            if (!Application.isPlaying) return 0f;
            float best = CommonData.Instance != null ? CommonData.Instance.ThumbstickAxis.y : 0f;
            try
            {
                float p = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick).y;
                if (Mathf.Abs(p) > Mathf.Abs(best)) best = p;
                float s = OVRInput.Get(OVRInput.Axis2D.SecondaryThumbstick).y;
                if (Mathf.Abs(s) > Mathf.Abs(best)) best = s;
            }
            catch { }
            return best;
        }

        internal bool BeginCommentDrag(Transform directHand = null)
        {
            if (!CommentsOpen || commentDragging || !drawerRoot) return false;
            if (composer && composer.isFocused) composer.DeactivateInputField();
            if (!CommonData.TryBeginPanelGrabSurface(this, directHand ? null : drawerRay, directHand, out Ray grabRay))
                return false;

            var eye = ResolveCommentEye();
            Vector3 eyePos = eye ? eye.position : Vector3.zero;
            Quaternion eyeRot = eye ? eye.rotation : (main ? main.transform.rotation : Quaternion.identity);
            Vector3 eyeToPanel = drawerRoot.position - eyePos;
            Vector3 axisDir = eyeToPanel.sqrMagnitude > 1e-6f ? eyeToPanel : (eyeRot * Vector3.forward);

            commentDragPrevHandPos = grabRay.origin;
            commentDragPrevEyePos = eyePos;
            commentDragTargetWorldPos = drawerRoot.position;
            commentDragAxisRot = PlaceOnStart.FacingRotation(axisDir, eyeRot);
            commentDragging = true;
            Haptics.Tick();
            CursorVisualController.HideCurrentRaycasterCursorVisual();
            UpdateCommentDragVisual();
            return true;
        }

        internal void StopCommentDrag()
        {
            if (!commentDragging) return;
            commentDragging = false;
            if (drawerRoot && CommentsOpen)
            {
                hasCustomCommentPose = true;
                customCommentLocalPos = drawerRoot.localPosition;
                customCommentLocalRot = drawerRoot.localRotation;
            }
            CursorVisualController.ShowCurrentRaycasterCursorVisual();
            CommonData.ReleasePanelGrab(this);
            UpdateCommentDragVisual();
        }

        internal void SetCommentDragHover(bool hovered)
        {
            if (commentDragHovered == hovered) return;
            commentDragHovered = hovered;
            if (hovered && !commentDragging) Haptics.Hover();
            UpdateCommentDragVisual();
        }

        void UpdateCommentDragVisual()
        {
            if (commentDragPill)
            {
                commentDragPill.color = commentDragging
                    ? new Color(1f, 1f, 1f, .98f)
                    : commentDragHovered
                        ? new Color(1f, 1f, 1f, .78f)
                        : new Color(1f, 1f, 1f, .46f);
            }
            if (commentDragCaption)
            {
                commentDragCaption.text = commentDragging ? "拖动中 · 摇杆前后调距" : "按住拖动评论区";
                commentDragCaption.color = commentDragging
                    ? Color.white
                    : commentDragHovered
                        ? new Color(1f, 1f, 1f, .92f)
                        : Style.muted;
            }
        }

        internal void UpdateCommentDrag()
        {
            if (!commentDragging) return;
            if (!CommentsOpen || !drawerRoot || !drawerRoot.gameObject.activeInHierarchy ||
                !CommonData.TryGetPanelRay(this, out Ray grabRay))
            {
                StopCommentDrag();
                return;
            }

            float dt = (Application.isPlaying && Time.unscaledDeltaTime > 0.0005f)
                ? Mathf.Min(Time.unscaledDeltaTime, 0.05f)
                : 0.05f;
            var eye = ResolveCommentEye();
            Vector3 eyePos = eye ? eye.position : Vector3.zero;
            Quaternion eyeRot = eye ? eye.rotation : (main ? main.transform.rotation : Quaternion.identity);

            Vector3 relativeHandDelta = (grabRay.origin - commentDragPrevHandPos) - (eyePos - commentDragPrevEyePos);
            Vector3 eyeToPanel = drawerRoot.position - eyePos;
            Vector3 panelDir = eyeToPanel.sqrMagnitude > 1e-6f ? eyeToPanel : (eyeRot * Vector3.forward);
            Quaternion currentAxisRot = PlaceOnStart.FacingRotation(panelDir, eyeRot);
            Vector3 localEyeToPanel = Quaternion.Inverse(currentAxisRot) * eyeToPanel;
            Vector3 localHandDelta = Quaternion.Inverse(commentDragAxisRot) * relativeHandDelta;

            float maxDist = ScreenSpatialLimits.MaxDistance;
            float distFactor = Mathf.Clamp(localEyeToPanel.z, CommentMinGainDistance, maxDist);
            float depthLeverage = Mathf.Lerp(1.0f, CommentDepthLeverage, Mathf.InverseLerp(0.6f, 2.5f, distFactor));
            Vector3 scaledLocalDelta = new Vector3(
                localHandDelta.x * distFactor * CommentDragGain,
                localHandDelta.y * distFactor * CommentDragGain,
                localHandDelta.z * distFactor * CommentDragGain * depthLeverage);

            Vector3 targetLocal = Quaternion.Inverse(currentAxisRot) * (commentDragTargetWorldPos - commentDragPrevEyePos);
            targetLocal += scaledLocalDelta;
            if (targetLocal.z < CommentMinDistance) targetLocal.z = CommentMinDistance;
            commentDragTargetWorldPos = eyePos + currentAxisRot * targetLocal;

            float stickY = ReadCommentThumbstickY();
            if (Mathf.Abs(stickY) > CommentThumbstickDeadzone)
            {
                float input = Mathf.Sign(stickY) * (Mathf.Abs(stickY) - CommentThumbstickDeadzone) / (1f - CommentThumbstickDeadzone);
                Vector3 eyeToTarget = commentDragTargetWorldPos - eyePos;
                float targetDist = eyeToTarget.magnitude;
                Vector3 radialDir = targetDist > 1e-4f ? (eyeToTarget / targetDist) : (eyeRot * Vector3.forward);
                float speed = Mathf.Clamp(targetDist * CommentThumbstickSpeedScale, CommentThumbstickMinSpeed, CommentThumbstickMaxSpeed);
                float nextDist = Mathf.Clamp(targetDist + input * speed * dt, CommentMinDistance, maxDist);
                commentDragTargetWorldPos = eyePos + radialDir * nextDist;
            }

            Vector3 rawOffset = commentDragTargetWorldPos - eyePos;
            float rawMag = rawOffset.magnitude;
            Vector3 clampedDir = rawMag > 1e-6f ? (rawOffset / rawMag) : (eyeRot * Vector3.forward);
            float clampedDist = Mathf.Clamp(rawMag, CommentMinDistance, maxDist);
            Vector3 clampedTarget = eyePos + clampedDir * clampedDist;
            commentDragTargetWorldPos = clampedTarget;

            drawerRoot.position = CommonMath.SafeVector3(
                Application.isPlaying
                    ? Vector3.Lerp(drawerRoot.position, clampedTarget, Mathf.Clamp01(dt * CommentDragLerpSpeed))
                    : clampedTarget);

            Quaternion targetRot = ComputeCommentFacingRotation(drawerRoot.position - eyePos, eyeRot);
            float angle = Quaternion.Angle(drawerRoot.rotation, targetRot);
            float rotStep = Application.isPlaying ? Mathf.Clamp01((90f * dt) / Mathf.Max(angle, 10f)) : 1f;
            drawerRoot.rotation = CommonMath.SafeQuaternion(Quaternion.Slerp(drawerRoot.rotation, targetRot, rotStep));

            commentDragPrevHandPos = grabRay.origin;
            commentDragPrevEyePos = eyePos;
            commentDragAxisRot = currentAxisRot;

            hasCustomCommentPose = true;
            customCommentLocalPos = drawerRoot.localPosition;
            customCommentLocalRot = drawerRoot.localRotation;
        }

        bool CanRestoreCustomCommentPose()
        {
            if (!hasCustomCommentPose || !drawerRoot || !drawerRoot.parent) return false;
            Vector3 worldPos = drawerRoot.parent.TransformPoint(customCommentLocalPos);
            var eye = ResolveCommentEye();
            if (!eye) return true;
            float dist = Vector3.Distance(eye.position, worldPos);
            return dist >= CommentMinDistance * 0.7f && dist <= ScreenSpatialLimits.MaxDistance + 1.0f;
        }

        void PlaceComments(bool resetPose = false)
        {
            if (resetPose)
            {
                StopCommentDrag();
                hasCustomCommentPose = false;
                commentSize = 1;
            }
            drawerRoot.localScale = Vector3.one * (.7f + commentSize * .15f);
            if (!resetPose && CanRestoreCustomCommentPose())
            {
                drawerRoot.localPosition = customCommentLocalPos;
                drawerRoot.localRotation = customCommentLocalRot;
            }
            else
            {
                hasCustomCommentPose = false;
                float offset = (front.rect.width * .0005f + .18f) * drawerRoot.lossyScale.x;
                drawerRoot.position = main.transform.position - main.transform.forward * Style.drawerDepthMetres
                    + main.transform.right * offset;
                drawerRoot.rotation = main.transform.rotation;
            }
            if (sizeButton)
                sizeButton.GetComponentInChildren<TMP_Text>().text = commentSize == 1 ? "大小·中" : commentSize == 2 ? "大小·大" : "大小·小";
        }

        void BuildComments()
        {
            float w = Mathf.Round(Style.drawerSize.x * .65f), h = Style.drawerSize.y;
            SetDrawerSize(new Vector2(w, h));
            float width = w - 64f;
            // Keep text readable over bright, moving video inside the frosted glass shader
            // so contrast follows the exact 60px SDF rounded corners without corner overhang.
            if (drawerGlass) drawerGlass.SetBackdropColors(CommentFillColor, CommentFallbackColor);

            // Empty header space acts as a natural drag handle behind the header buttons.
            var headerDrag = Rect(sheet, "CommentHeaderDrag");
            Box(headerDrag, 0f, 0f, w, 88f);
            HitPlate(headerDrag);
            headerDrag.gameObject.AddComponent<CommentDragHandle>().Bind(this, withVisualFeedback: false);

            discussion = Rect(sheet, "Discussion");
            Stretch(discussion);
            Button ActionButton(string label, System.Action action, float x, float y, float size, bool active = false,
                RectTransform parent = null)
            {
                var b = PillButton(parent ? parent : sheet, label, action, Style, active, false, 20);
                Box((RectTransform)b.transform, x, y, size, 52f);
                return b;
            }
            commentsTab = ActionButton("评论", () => ShowCommentTab(commentsTab), 32, 23, 96, true);
            introTab = ActionButton("简介", () => ShowCommentTab(introTab), 140, 23, 96);
            writeTab = ActionButton("写评论", () => ShowCommentTab(writeTab), 248, 23, 112);
            sizeButton = ActionButton("评论大小", () =>
            {
                commentSize = (commentSize + 1) % 3;
                PlaceComments();
            }, w - 352, 23, 104);
            resetPoseButton = ActionButton("复位", () =>
            {
                Haptics.Click();
                PlaceComments(resetPose: true);
            }, w - 236, 23, 92);
            resetPoseButton.name = "评论复位";
            PlaceComments();
            sort = ActionButton("最热", () =>
            {
                newest = !newest;
                sort.GetComponentInChildren<TMP_Text>().text = newest ? "最新" : "最热";
                pages.Clear();
                pages.Add("");
                LoadComments();
            }, 376, 23, 116, parent: discussion);
            returnToList = ActionButton("返回评论", LeaveThread, 376, 23, 116, parent: discussion);
            ActionButton("刷新", () => LoadComments(), 504, 23, 84, parent: discussion);
            listHint = PanelText(discussion, "Comments status", "", 20, Style.muted);
            Box(listHint.rectTransform, 32, h - 122, width - 440, 52);

            commentScroll = Reader(discussion, "Comments", width, h - 230);
            pageLabel = PanelText(discussion, "Comment page", "", 20, Style.muted, true);
            Box(pageLabel.rectTransform, w - 304, h - 122, 120, 52);
            prevPage = ActionButton("上一页", () =>
            {
                if (ActivePages.Count <= 1) return;
                ActivePages.RemoveAt(ActivePages.Count - 1);
                LoadComments();
            }, w - 456, h - 122, 132, parent: discussion);
            nextPage = ActionButton("下一页", () =>
            {
                if (string.IsNullOrEmpty(nextCursor)) return;
                ActivePages.Add(nextCursor);
                LoadComments();
            }, w - 164, h - 122, 132, parent: discussion);

            editor = Rect(sheet, "Composer");
            Stretch(editor);
            var video = PanelText(editor, "Comment video", current.Title ?? "", 23, Style.ink);
            video.fontStyle = FontStyles.Bold;
            Box(video.rectTransform, 32, 94, width - 380, 46);
            var account = home.Repository.Bilibili;
            var byline = PanelText(editor, "Comment account",
                account.CanInteract ? "发布账号  " + account.UserName : BilibiliClient.LoginRequired, 19, Style.muted);
            Box(byline.rectTransform, w - 392, 94, 360, 46);
            composerLabel = PanelText(editor, "Reply recipient", "发表评论", 23, Style.ink);
            Box(composerLabel.rectTransform, 32, 148, width - 128, 52);
            cancelReply = ActionButton("取消回复", () => SetReply(null), w - 156, 148, 124, parent: editor);
            cancelReply.gameObject.SetActive(false);
            composer = Input(editor, "", "写下你的评论", Style, null);
            composer.name = "评论输入";
            composer.GetComponentInChildren<Button>(true).gameObject.SetActive(false);
            composer.characterLimit = 1000;
            composer.lineType = TMP_InputField.LineType.MultiLineNewline;
            composer.shouldHideSoftKeyboard = false;
            Box((RectTransform)composer.transform, 32, 212, width, h - 366);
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
            sendHint = PanelText(editor, "Comment result", "", 19, Style.muted);
            sendHint.textWrappingMode = TextWrappingModes.Normal;
            Box(sendHint.rectTransform, 32, h - 142, width - 196, 72);
            send = ActionButton("发送", SubmitComment, w - 208, h - 128, 176, true, editor);
            send.name = "发送评论";
            composer.interactable = account.CanInteract;
            composer.onValueChanged.AddListener(_ =>
            {
                if (!sending) sendHint.text = "";
                UpdateSend();
            });
            UpdateSend();
            editor.gameObject.SetActive(false);

            // Dedicated bottom drag bar (reuses CommonData panel grab, zero extra OVROverlay slots).
            var dragBar = Rect(sheet, "CommentDragBar");
            Box(dragBar, 32f, h - CommentDragBarHeight - CommentDragBarBottomMargin, width, CommentDragBarHeight);
            HitPlate(dragBar);
            dragBar.gameObject.AddComponent<CommentDragHandle>().Bind(this, withVisualFeedback: true);

            var pillRect = Rect(dragBar, "CommentDragPill");
            Box(pillRect, (width - 220f) * 0.5f, 8f, 220f, 8f);
            commentDragPill = RoundedSurface(pillRect, Color.white, 4f, false);

            commentDragCaption = PanelText(dragBar, "CommentDragHint", "按住拖动评论区", 17f, Style.muted, true);
            Box(commentDragCaption.rectTransform, (width - 360f) * 0.5f, 20f, 360f, 24f);
            UpdateCommentDragVisual();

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
                if (root == 0 && page.TotalCount >= 0 && current != null)
                {
                    bool statsChanged = current.MergeBilibiliStats(new BilibiliMediaStats { Replies = page.TotalCount });
                    if (statsChanged && introScroll && introScroll.gameObject.activeSelf)
                        ShowCommentTab(introTab);
                }
                nextCursor = page.Next;
                nextPage.interactable = !string.IsNullOrEmpty(nextCursor);
                long totalReplies = root == 0
                    ? (page.TotalCount >= 0 ? page.TotalCount : (current?.BilibiliStats?.Replies ?? -1))
                    : -1;
                string defaultHint = thread != null
                    ? "楼中楼回复"
                    : (totalReplies > 0 ? $"共 {BilibiliStatsRules.FormatCount(totalReplies)} 条评论" : "");
                listHint.text = page.Error ?? (page.Items.Count == 0 ? "暂无评论" : defaultHint);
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
            if (target != null) ShowCommentTab(writeTab);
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
