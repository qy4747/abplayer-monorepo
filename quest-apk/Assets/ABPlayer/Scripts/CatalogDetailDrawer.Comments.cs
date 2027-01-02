using System.Collections.Generic;
using ABPlayer.Interaction;
using Oculus.Interaction;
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
        const float CommentMaxDistance = 5.0f;
        // Keep seated fixed-venue comments in front of near venue furniture (~1m) so PICO Overlay
        // compositing never draws a behind-table panel over foreground props (reverse-parallax illusion).
        const float FixedVenueCommentMaxDistance = 0.95f;
        const float CommentDragLerpSpeed = 12f;
        const float CommentHorizontalAlignedAngle = 6.0f;
        const float CommentHorizontalBlendAngle = 14.0f;
        const float CommentThumbstickDeadzone = 0.12f;
        const float CommentThumbstickMinSpeed = 1.4f;
        const float CommentThumbstickMaxSpeed = 4.5f;
        const float CommentThumbstickSpeedScale = 2.0f;
        const float CommentDragBarHeight = 48f;
        const float CommentDragBarBottomMargin = 8f;
        // Solid matte dark backdrop for comments (live frosted blur suppressed; keeps 60px SDF corners & rim).
        static readonly Vector4 CommentFillColor = new Vector4(.016f, .018f, .025f, .78f);
        static readonly Vector4 CommentFallbackColor = new Vector4(.014f, .016f, .024f, .97f);
        static float EffectiveCommentMaxDistance =>
            FixedVenueAdapter.IsSeated ? FixedVenueCommentMaxDistance : CommentMaxDistance;

        long commentAid;
        System.Func<string, System.Action<BilibiliClient.CommentPage>, System.Collections.IEnumerator> readComments;
        int pageRequest;
        int introStatsRevision = int.MinValue;
        bool newest, sending, relatedLoading;
        ScrollRect commentScroll, introScroll;
        RectTransform commentBody, discussion, editor;
        Button commentsTab, introTab, relatedTab, writeTab, resetPoseButton, sizeButton;
        RectTransform relatedGrid;
        TMP_Text relatedHint;
        Button relatedRetry;
        CatalogPage relatedPage;
        (Button button, RawImage cover, TMP_Text title, TMP_Text author, TMP_Text duration)[] relatedCards;
        Image commentDragPill;
        TMP_Text commentDragCaption;
        [System.Serializable]
        sealed class CommentPreferences
        {
            public bool biliOpen, douyinOpen, moved;
            public int size = 1;
            public string biliTab, douyinTab;
            public Vector3 position;
            public Quaternion rotation = Quaternion.identity;
        }
        const string CommentKey = "ABPlayer.Pico.Comments";
        readonly CommentPreferences prefs = new();

        void LoadCommentPreferences()
        {
#if ABPLAYER_PICO && !UNITY_EDITOR
            if (!PlayerPrefs.HasKey(CommentKey)) return;
            try { JsonUtility.FromJsonOverwrite(PlayerPrefs.GetString(CommentKey), prefs); }
            catch (System.ArgumentException) { return; }
            prefs.size = Mathf.Clamp(prefs.size, 0, 2);
            prefs.moved &= float.IsFinite(prefs.position.sqrMagnitude) &&
                Mathf.Abs(Quaternion.Dot(prefs.rotation, prefs.rotation) - 1f) < .001f;
#endif
        }

        void SaveCommentPreferences()
        {
#if ABPLAYER_PICO && !UNITY_EDITOR
            PlayerPrefs.SetString(CommentKey, JsonUtility.ToJson(prefs));
            PlayerPrefs.Save();
#endif
        }

        internal bool WantsComments(bool external)
        {
#if ABPLAYER_PICO
            if (IsOpen || !(external ? prefs.douyinOpen : prefs.biliOpen)) return false;
            var view = PlayerApp.GetViewModel();
            return !view || (view.CurrentView.Value?.IsFeedStream == true && !view.SettingsOverlayOpen.Value);
#else
            return false;
#endif
        }

        // Navigating away, opening settings and changing projection also close the drawer.
        internal void CloseByUser()
        {
            if (CommentsOpen)
            {
                if (ExternalCommentsOpen) prefs.douyinOpen = false;
                else prefs.biliOpen = false;
                SaveCommentPreferences();
            }
            Close();
        }
        bool commentDragging, commentDragHovered;
        Vector3 commentDragPrevHandPos, commentDragPrevEyePos, commentDragTargetWorldPos;
        Quaternion commentDragAxisRot = Quaternion.identity;
        TMP_InputField composer;
        TMP_Text pageLabel, listHint, composerLabel, sendHint, composerVideo, composerAccount;
        Button prevPage, nextPage, sort, send, cancelReply, returnToList;
        Comment thread, replyTo;
        readonly List<string> pages = new();
        readonly List<string> threadPages = new();
        List<string> ActivePages => thread == null ? pages : threadPages;
        string nextCursor;
        float listPosition;
        internal bool ExternalCommentsOpen => readComments != null;
        internal bool ShowingRecommendations => relatedGrid && relatedGrid.gameObject.activeSelf;
        internal bool CommentsOpen => commentAid > 0 || ExternalCommentsOpen || ShowingRecommendations;
        internal bool IsCommentDragging => commentDragging;
        internal bool IsCommentEditing => CommentsOpen && composer && composer.isFocused;
#if UNITY_EDITOR
        bool? testCommentsPointedOverride;
#endif
        internal bool IsCommentsPointed
        {
            get
            {
                if (!CommentsOpen || !drawerRoot || !drawerRoot.gameObject.activeInHierarchy || !drawerRay) return false;
#if UNITY_EDITOR
                if (testCommentsPointedOverride.HasValue) return testCommentsPointedOverride.Value;
#endif
                if (drawerRay.State == InteractableState.Hover || drawerRay.State == InteractableState.Select) return true;
                var cd = CommonData.Instance;
                if (!cd) return false;
                return IsRayOnDrawer(cd.rightControllerRayInteractor) ||
                       IsRayOnDrawer(cd.leftControllerRayInteractor) ||
                       IsRayOnDrawer(cd.rightHandRayInteractor) ||
                       IsRayOnDrawer(cd.leftHandRayInteractor);
            }
        }

        bool IsRayOnDrawer(RayInteractor ray)
        {
            if (!ray || !ray.isActiveAndEnabled) return false;
#if ABPLAYER_PICO
            if (ray.State == InteractorState.Disabled) return false;
#endif
            var hit = ray.SelectedInteractable ? ray.SelectedInteractable
                : ray.Interactable ? ray.Interactable
                : ray.Candidate;
            return hit == drawerRay;
        }

        internal void OpenComments(CatalogMedia media, long aid,
            System.Func<string, System.Action<BilibiliClient.CommentPage>, System.Collections.IEnumerator> reader = null)
        {
            if (media == null || (reader == null && (media.Source != "bilibili" || aid <= 0))) return;
            bool switching = reader != null && ExternalCommentsOpen;
            if (!switching) Close();
            version++;
            current = media;
            readComments = reader;
            commentAid = aid;
            if (!switching)
            {
                detail = similar = previews = null;
                similarScroll = tagScroll = null;
                similarList = null;
                retryConnection.gameObject.SetActive(false);
                sheet.gameObject.SetActive(false);
                ShowComments();
                PresentDrawer();
                PlaceComments();
            }
            pageRequest++;
            pages.Clear();
            introStatsRevision = int.MinValue;
#if ABPLAYER_PICO
            var last = ExternalCommentsOpen ? prefs.douyinTab : prefs.biliTab;
            ShowCommentTab(last switch
            {
                "intro" => introTab,
                "related" when !ExternalCommentsOpen => relatedTab,
                "write" when !ExternalCommentsOpen => writeTab,
                _ => commentsTab
            });
#else
            ShowCommentTab(commentsTab);
#endif
        }

        internal void FollowRecommendations(CatalogMedia media, long aid)
        {
            if (!ShowingRecommendations || (current == media && commentAid == aid)) return;
            // The feed changes before the player resolves the new archive ID.
            version++;
            ResetDiscussion();
            current = media;
            commentAid = aid;
            ShowComments();
            ShowCommentTab(relatedTab);
        }

        void ClearComments()
        {
            StopCommentDrag();
            commentDragHovered = false;
#if UNITY_EDITOR
            testCommentsPointedOverride = null;
#endif
            commentAid = 0;
            readComments = null;
            ResetDiscussion();
            if (relatedGrid) relatedGrid.gameObject.SetActive(false);
            commentBody.gameObject.SetActive(false);
            drawerRoot.localScale = Vector3.one;
            UpdateCommentDragVisual();
        }

        void ResetDiscussion()
        {
            introStatsRevision = int.MinValue;
            pageRequest++;
            if (relatedGrid)
            {
                if (home.Network) home.Network.Covers.UnbindTree(relatedGrid);
                foreach (var card in relatedCards) card.button.gameObject.SetActive(false);
                relatedPage = null;
                relatedLoading = false;
            }
            if (composer)
            {
                composer.DeactivateInputField();
                composer.SetTextWithoutNotify("");
                sendHint.text = "";
            }
            thread = replyTo = null;
            newest = sending = false;
            pages.Clear();
            threadPages.Clear();
            nextCursor = null;
        }

        bool DismissCommentStep()
        {
            if (commentDragging) { StopCommentDrag(); return true; }
            if (composer && composer.isFocused) { composer.DeactivateInputField(); return true; }
            if (ShowingRecommendations && commentAid <= 0) return false;
            if (!discussion.gameObject.activeSelf) { ShowCommentTab(commentsTab); return true; }
            if (thread == null) return false;
            LeaveThread();
            return true;
        }

        internal void ScrollComments(float delta)
        {
            if (!CommentsOpen || commentDragging || ShowingRecommendations || (editor && editor.gameObject.activeSelf)) return;
            var scroll = introScroll && introScroll.gameObject.activeSelf ? introScroll : commentScroll;
            if (!scroll || !scroll.content || IsCommentEditing) return;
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
            if (!CommentsOpen || (ExternalCommentsOpen && (tab == relatedTab || tab == writeTab))) return;
#if ABPLAYER_PICO
            string selected = tab == relatedTab ? "related" : tab == introTab ? "intro" : tab == writeTab ? "write" : "comments";
            ref bool open = ref (ExternalCommentsOpen ? ref prefs.douyinOpen : ref prefs.biliOpen);
            ref string last = ref (ExternalCommentsOpen ? ref prefs.douyinTab : ref prefs.biliTab);
            if (!open || last != selected)
            {
                open = true;
                last = selected;
                SaveCommentPreferences();
            }
#endif
            if (composer && tab != writeTab) composer.DeactivateInputField();
            int statsRevision = current?.BilibiliStats?.Revision ?? -1;
            if (tab == introTab && (!introScroll || introStatsRevision != statsRevision))
            {
                introStatsRevision = statsRevision;
                float width = commentScroll.content.sizeDelta.x;
                if (!introScroll) introScroll = Reader(commentBody, "Introduction", width, Style.drawerSize.y - 164f);
                else Clear(introScroll.content);
                introScroll.StopMovement();
                introScroll.content.anchoredPosition = Vector2.zero;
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
                if (readComments == null)
                    Line("Intro body", string.IsNullOrEmpty(description) || description == "-" ? "暂无简介" : description, 24, Style.ink);
                introScroll.content.sizeDelta = new Vector2(width, y);
            }
            discussion.gameObject.SetActive(tab == commentsTab);
            if (introScroll) introScroll.gameObject.SetActive(tab == introTab);
            if (editor) editor.gameObject.SetActive(tab == writeTab);
            if (tab == relatedTab && !relatedGrid) BuildRelatedGrid();
            if (relatedGrid) relatedGrid.gameObject.SetActive(tab == relatedTab);
            SetPillSelected(commentsTab, tab == commentsTab);
            SetPillSelected(introTab, tab == introTab);
            SetPillSelected(relatedTab, tab == relatedTab);
            SetPillSelected(writeTab, tab == writeTab);
            if (tab == relatedTab)
            {
                if (relatedPage == null) LoadRelated();
                else BindRelatedCards();
            }
            if (tab == commentsTab && pages.Count == 0) LoadComments();
        }

        void BuildRelatedGrid()
        {
            const int columns = 3;
            const float gap = 16f;
            float width = front.sizeDelta.x - 64f, height = front.sizeDelta.y - 164f;
            float w = (width - 2 * gap) / columns, h = (height - gap) * .5f;
            float coverHeight = Mathf.Round(w * 9f / 16f);
            relatedGrid = Rect(commentBody, "Bilibili recommendations");
            Box(relatedGrid, 32, 94, width, height);
            relatedHint = PanelText(relatedGrid, "Related status", "", 22, Style.muted, true);
            Box(relatedHint.rectTransform, 0, height * .5f - 64, width, 52);
            relatedRetry = ActionButton("重试", LoadRelated, (width - 128) * .5f, height * .5f + 12, 128, parent: relatedGrid);
            relatedCards = new (Button, RawImage, TMP_Text, TMP_Text, TMP_Text)[BilibiliClient.RelatedCount];
            for (int i = 0; i < relatedCards.Length; i++)
            {
                int index = i;
                var button = PictureButton(relatedGrid, "Related " + i, () => PlayRelated(index));
                var rect = (RectTransform)button.transform;
                Box(rect, i % columns * (w + gap), i / columns * (h + gap), w, h);
                var cover = Picture(rect, "Cover", "", cornerRadius: 16);
                Box(cover.rectTransform, 0, 0, w, coverHeight);
                var badge = Rect(rect, "Duration");
                RoundedSurface(badge, new Color(0, 0, 0, .74f), 10, false);
                var time = PanelText(badge, "Time", "", 17, Color.white, true);
                Stretch(time.rectTransform);
                var title = PanelText(rect, "Title", "", 21, Style.ink);
                title.textWrappingMode = TextWrappingModes.Normal;
                title.alignment = TextAlignmentOptions.TopLeft;
                title.maxVisibleLines = 2;
                Box(title.rectTransform, 6, coverHeight + 7, w - 12, 63);
                var author = PanelText(rect, "Author", "", 18, Style.muted);
                Box(author.rectTransform, 6, h - 45, w - 12, 34);
                relatedCards[i] = (button, cover, title, author, time);
                button.gameObject.SetActive(false);
            }
        }

        void LoadRelated()
        {
            if (relatedLoading) return;
            relatedHint.text = "正在加载推荐…";
            relatedRetry.gameObject.SetActive(false);
            if (commentAid <= 0) return;
            int request = version;
            relatedLoading = true;
            relatedPage = null;
            home.Network.StartCoroutine(home.Repository.Bilibili.RelatedVideos(commentAid, page =>
            {
                if (!this || version != request || !CommentsOpen) return;
                relatedLoading = false;
                relatedPage = page;
                if (ShowingRecommendations) BindRelatedCards();
            }));
        }

        void BindRelatedCards()
        {
            relatedHint.text = relatedPage.Message;
            relatedRetry.gameObject.SetActive(relatedPage.Items.Count == 0);
            for (int i = 0; i < relatedPage.Items.Count; i++)
            {
                var media = relatedPage.Items[i];
                var card = relatedCards[i];
                card.button.gameObject.SetActive(true);
                card.title.text = media.Title;
                card.author.text = media.Author;
                card.duration.text = CatalogHomeView.FormatDuration(media.Duration);
                var badge = (RectTransform)card.duration.transform.parent;
                badge.gameObject.SetActive(media.Duration > 0);
                float w = Mathf.Ceil(card.duration.preferredWidth) + 20f;
                Box(badge, card.cover.rectTransform.sizeDelta.x - w - 9f, card.cover.rectTransform.sizeDelta.y - 40f, w, 30f);
                home.Network.BindCover(card.cover, media.Cover, null);
            }
        }

        void PlayRelated(int index)
        {
            if (!ShowingRecommendations || relatedPage == null || index >= relatedPage.Items.Count ||
                PlaybackControlsController.IsViewingInputLocked) return;
            var selected = relatedPage.Items[index];
            var queue = new List<CatalogMedia> { current, selected };
            foreach (var item in relatedPage.Items) if (item != selected) queue.Add(item);
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(selected, home.Repository.Find(selected), playlist: queue);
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
                prefs.moved = true;
                prefs.position = drawerRoot.localPosition;
                prefs.rotation = drawerRoot.localRotation;
                SaveCommentPreferences();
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

            float maxDist = EffectiveCommentMaxDistance;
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

            prefs.moved = true;
            prefs.position = drawerRoot.localPosition;
            prefs.rotation = drawerRoot.localRotation;
        }

        bool CanRestoreCustomCommentPose()
        {
            if (!prefs.moved || !drawerRoot || !drawerRoot.parent) return false;
            Vector3 worldPos = drawerRoot.parent.TransformPoint(prefs.position);
            var eye = ResolveCommentEye();
            if (!eye) return true;
            float dist = Vector3.Distance(eye.position, worldPos);
            float maxDist = EffectiveCommentMaxDistance;
            float margin = FixedVenueAdapter.IsSeated ? 0.08f : 1.0f;
            return dist >= CommentMinDistance * 0.7f && dist <= maxDist + margin;
        }

        void PlaceComments(bool resetPose = false)
        {
            if (resetPose)
            {
                StopCommentDrag();
                prefs.moved = false;
                prefs.size = 1;
                SaveCommentPreferences();
            }
            drawerRoot.localScale = Vector3.one * (.7f + prefs.size * .15f);
            if (!resetPose && CanRestoreCustomCommentPose())
            {
                drawerRoot.localPosition = prefs.position;
                drawerRoot.localRotation = prefs.rotation;
            }
            else
            {
                float offset = (front.rect.width * .0005f + .18f) * drawerRoot.lossyScale.x;
                if (readComments != null && !FixedVenueAdapter.IsSeated && Relighted.GetScreenTransform() is { } screen)
                    offset = Mathf.Abs(screen.lossyScale.x) * .5f + (front.rect.width * .0005f + .03f) * drawerRoot.lossyScale.x;
                Vector3 pos = main.transform.position - main.transform.forward * Style.drawerDepthMetres
                    + main.transform.right * offset;
                if (FixedVenueAdapter.IsSeated)
                {
                    var eye = ResolveCommentEye();
                    if (eye)
                    {
                        Vector3 eyeToPos = pos - eye.position;
                        float maxDist = EffectiveCommentMaxDistance;
                        if (eyeToPos.magnitude > maxDist)
                            pos = eye.position + eyeToPos.normalized * maxDist;
                    }
                }
                drawerRoot.position = pos;
                drawerRoot.rotation = main.transform.rotation;
            }
            if (sizeButton)
                sizeButton.GetComponentInChildren<TMP_Text>().text = prefs.size == 1 ? "大小·中" : prefs.size == 2 ? "大小·大" : "大小·小";
        }

        void ShowComments()
        {
            float w = Mathf.Round(Style.drawerSize.x * .65f), h = Style.drawerSize.y;
#if ABPLAYER_PICO
            // Keep one two-texel-per-unit comments surface warm, even when the drawer is hidden.
            var overlay = front.GetComponent<PlayerOverlayCanvas>();
            overlay.releaseOnDisable = false;
            overlay.maxTextureSize = 1024;
#endif
            SetDrawerSize(new Vector2(w, h));
            // Disable live camera/environment frosted blur on comments for crisp text readability
            // without head-motion freeze/jump, while preserving exact 60px SDF rounded corners & rim.
            if (drawerGlass)
            {
                drawerGlass.SetBackdropColors(CommentFillColor, CommentFallbackColor);
                drawerGlass.SetLiveGlassSuppressed(true);
            }

            if (!commentBody) BuildComments(w, h);
            commentBody.gameObject.SetActive(true);
            writeTab.gameObject.SetActive(!ExternalCommentsOpen);
            relatedTab.gameObject.SetActive(!ExternalCommentsOpen);
            commentsTab.interactable = introTab.interactable = writeTab.interactable = ExternalCommentsOpen || commentAid > 0;
            sort.GetComponentInChildren<TMP_Text>().text = "最热";
            if (!ExternalCommentsOpen)
            {
                if (!editor) BuildComposer(w, h);
                var account = home.Repository.Bilibili;
                composerVideo.text = current.Title ?? "";
                composerAccount.text = account.CanInteract ? "发布账号  " + account.UserName : BilibiliClient.LoginRequired;
                composer.interactable = account.CanInteract;
                composerLabel.text = "发表评论";
                cancelReply.gameObject.SetActive(false);
                UpdateSend();
            }
            persistentClose.transform.SetAsLastSibling();
        }

        Button ActionButton(string label, System.Action action, float x, float y, float size, bool active = false,
            RectTransform parent = null)
        {
            var b = PillButton(parent ? parent : commentBody, label, action, Style, active, false, 20);
            Box((RectTransform)b.transform, x, y, size, 52f);
            return b;
        }

        void BuildComments(float w, float h)
        {
            float width = w - 64f;
            commentBody = Rect(front, "Comments body");
            Stretch(commentBody);
            var headerDrag = Rect(commentBody, "CommentHeaderDrag");
            Box(headerDrag, 0f, 0f, w, 88f);
            HitPlate(headerDrag);
            headerDrag.gameObject.AddComponent<CommentDragHandle>().Bind(this, withVisualFeedback: false);

            discussion = Rect(commentBody, "Discussion");
            Stretch(discussion);
            commentsTab = ActionButton("评论", () => ShowCommentTab(commentsTab), 32, 23, 84, true);
            introTab = ActionButton("简介", () => ShowCommentTab(introTab), 124, 23, 84);
            relatedTab = ActionButton("推荐", () => ShowCommentTab(relatedTab), 216, 23, 84);
            writeTab = ActionButton("写评论", () => ShowCommentTab(writeTab), 308, 23, 104);
            sizeButton = ActionButton("评论大小", () =>
            {
                prefs.size = (prefs.size + 1) % 3;
                SaveCommentPreferences();
                PlaceComments();
            }, w - 352, 23, 104);
            resetPoseButton = ActionButton("复位", () =>
            {
                Haptics.Click();
                PlaceComments(resetPose: true);
            }, w - 236, 23, 92);
            resetPoseButton.name = "评论复位";
            sort = ActionButton("最热", () =>
            {
                newest = !newest;
                sort.GetComponentInChildren<TMP_Text>().text = newest ? "最新" : "最热";
                pages.Clear();
                LoadComments();
            }, 428, 23, 116, parent: discussion);
            returnToList = ActionButton("返回评论", LeaveThread, 428, 23, 116, parent: discussion);
            ActionButton("刷新", () => LoadComments(), 552, 23, 84, parent: discussion);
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

            // Dedicated bottom drag bar (reuses CommonData panel grab, zero extra OVROverlay slots).
            var dragBar = Rect(commentBody, "CommentDragBar");
            Box(dragBar, 32f, h - CommentDragBarHeight - CommentDragBarBottomMargin, width, CommentDragBarHeight);
            HitPlate(dragBar);
            dragBar.gameObject.AddComponent<CommentDragHandle>().Bind(this, withVisualFeedback: true);

            var pillRect = Rect(dragBar, "CommentDragPill");
            Box(pillRect, (width - 220f) * 0.5f, 8f, 220f, 8f);
            commentDragPill = RoundedSurface(pillRect, Color.white, 4f, false);

            commentDragCaption = PanelText(dragBar, "CommentDragHint", "按住拖动评论区", 17f, Style.muted, true);
            Box(commentDragCaption.rectTransform, (width - 360f) * 0.5f, 20f, 360f, 24f);
            UpdateCommentDragVisual();

        }

        void BuildComposer(float w, float h)
        {
            float width = w - 64f;
            editor = Rect(commentBody, "Composer");
            Stretch(editor);
            composerVideo = PanelText(editor, "Comment video", "", 23, Style.ink);
            composerVideo.fontStyle = FontStyles.Bold;
            Box(composerVideo.rectTransform, 32, 94, width - 380, 46);
            composerAccount = PanelText(editor, "Comment account", "", 19, Style.muted);
            Box(composerAccount.rectTransform, w - 392, 94, 360, 46);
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
            composer.onValueChanged.AddListener(_ =>
            {
                if (!sending) sendHint.text = "";
                UpdateSend();
            });
            editor.gameObject.SetActive(false);
        }

        void LoadComments(float scroll = 0)
        {
            if (ActivePages.Count == 0) ActivePages.Add("");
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
            sort.gameObject.SetActive(thread == null && readComments == null);
            listHint.text = "正在加载…";
            long root = thread?.Id ?? 0;
            string cursor = ActivePages[ActivePages.Count - 1];
            var load = readComments != null ? readComments(cursor, Loaded) :
                home.Repository.Bilibili.Comments(commentAid, root, cursor, newest, Loaded);
            if (load != null) home.Network.StartCoroutine(load);
            void Loaded(BilibiliClient.CommentPage page)
            {
                if (!this || request != pageRequest || !CommentsOpen) return;
                if (readComments == null && root == 0 && page.TotalCount >= 0 && current != null)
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
            }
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
            if (!ExternalCommentsOpen && thread == null && item.Replies > 0)
            {
                var replies = PillButton(parent, item.Replies + " 条回复", () =>
                {
                    listPosition = parent.anchoredPosition.y;
                    thread = item;
                    threadPages.Clear();
                    LoadComments();
                }, Style, false, false, 18);
                Box((RectTransform)replies.transform, width - 232, y + 8, 130, 46);
            }
            if (readComments == null)
            {
                var reply = PillButton(parent, "回复", () => SetReply(item), Style, false, false, 19);
                reply.name = "Reply " + item.Id;
                Box((RectTransform)reply.transform, width - 92, y + 8, 90, 46);
            }
            var body = PanelText(parent, "Comment " + item.Id, item.Body, 23, Style.ink);
            name.richText = body.richText = false;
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
            if (sending || !send.interactable || commentAid <= 0 || ExternalCommentsOpen) return;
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
