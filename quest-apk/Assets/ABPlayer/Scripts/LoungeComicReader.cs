using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Borderless 2560px OVROverlay comic reader anchored to the main panel (UIParent / mainCanvas)
    /// on isolated Layer 22. Uses zero-redraw OpenXR quad translation for silky 90Hz horizontal
    /// page-turn slides, inertial webtoon scrolling, and center-tap immersive toolbar toggle.
    /// Execution order 100 runs strictly after CatalogPlaybackTransition (75) / PositionController
    /// and strictly before PlayerOverlayCanvas (105) / SharedOVROverlayCanvas (110).
    /// </summary>
    [DefaultExecutionOrder(100)]
    internal sealed partial class LoungeComicReader : MonoBehaviour
    {
        [Serializable]
        sealed class Bookmark
        {
            public string route, episode;
            public int page;
            public float ratio;
            public int mode;
        }

        static readonly Vector2 ComicCanvasSize = new(1920f, 1080f);
        static readonly Color PillBackdrop = new(.06f, .07f, .10f, .86f);
        static readonly Color NextChapterBackdrop = new(.13f, .24f, .44f, .94f);
        static readonly Color WebtoonBackdropColor = new(.09f, .10f, .13f, .94f);
        static readonly Color InkMuted = new(.90f, .92f, .96f, .95f);
        static readonly Color SpineShadowColor = new(0f, 0f, 0f, .24f);

        const float ComicViewportH = 1044f;
        const float SlideDuration = 0.15f;
        const float SlideDistanceUnits = 0.065f; // Rigid quad glide in canvas units (~65px at 1.0x), zero clipping & zero RT redraws
        const float CenterTapHalfWidth = 220f;
        const float BehindPanelOffset = 0.018f; // Keeps zoomed comic pages strictly behind TopBar & grab handles for both depth and raycasts.
        const float WebtoonEndOverscrollTrigger = 120f;
        const float WebtoonStickEndTriggerSec = 0.42f;

        CatalogHomeView home;
        NetworkManager network;
        Transform panelAnchor;
        FloatingOverlayHost comicHost;
        RectTransform comicContent;
        LoungeComicPointerSurface pointerSurface;
        LoungeTextures pages;

        LoungeItem chapter;
        LoungeChapter content;
        List<LoungeItem> chapters;
        int page, mode, version; // mode: 0 auto, 1 spread, 2 webtoon, 3 single
        float ratio, readerScale = 1f, saveAt;
        bool webtoon, autoDecided, dirty, pendingSave, open, stickTurnLatched;
        bool toolbarVisible;

        readonly RawImage[] printed = new RawImage[10];
        Image webtoonBackdrop;
        RectTransform centerSeamRect;
        RectTransform statusPillRect;
        TMP_Text pageStatus;
        RectTransform nextChapterPillRect;
        Button nextChapterButton;
        TMP_Text nextChapterLabel;
        RectTransform hintPillRect;
        CanvasGroup hintGroup;
        TMP_Text hintText;
        float hintUntil;

        // Rigid 90Hz horizontal slide & webtoon smooth/inertial motion
        bool slideActive;
        int slideSign;
        float slideStartTime;
        float currentSlideOffset;
        float webtoonVelocity;
        float webtoonJumpRemaining;
        float webtoonEndOverscroll;
        float webtoonStickEndHold;
        float knownWebtoonHeightSum;
        int knownWebtoonHeightCount;

        // Background next-chapter prefetch to eliminate chapter-end switch stalls
        LoungeItem prefetchedItem;
        LoungeItem prefetchingItem;
        LoungeChapter prefetchedContent;
        LoungeTextures prefetchedPages;
        int prefetchVersion;

        internal bool IsOpen => open;
        internal bool ToolbarVisible => toolbarVisible;
        internal bool Rtl => content?.Direction == "rtl";
        internal bool Spread => !webtoon && (mode == 1 || mode == 0);
        internal bool WebtoonMode => webtoon;
        internal int CurrentPage => page;
        internal int DisplayPage => TotalPages <= 0 ? 0 : (webtoon && Finished ? TotalPages : page + 1);
        internal int TotalPages => content?.Pages.Count ?? 0;
        internal int LoadedPageCount => pages?.Count ?? 0;
        internal Texture2D GetLoadedPage(int idx) => pages?.Get(idx);
        internal float ReaderScale => readerScale;
        internal LoungeItem ActiveChapter => chapter;
        internal bool OverlayOpen => comicHost != null && comicHost.IsOpen;
        internal event Action ToolbarChanged;

        float ComicSlotWidth => webtoon ? 940f : Spread ? 916f : 1820f;
        bool Finished => content != null && (webtoon
            ? LoungeRules.ComputeWebtoonRemainingHeight(content.Pages.Count, page, ratio, WebtoonHeight) <= ComicViewportH + 2f
            : page + (Spread ? 2 : 1) >= content.Pages.Count);
        LoungeItem NextChapterItem
        {
            get
            {
                if (chapters == null || chapter == null) return null;
                int idx = chapters.IndexOf(chapter);
                return idx >= 0 && idx + 1 < chapters.Count ? chapters[idx + 1] : null;
            }
        }

        internal void Initialize(CatalogHomeView owner, Transform anchor)
        {
            home = owner;
            network = owner.Network;
            panelAnchor = anchor;
            pages = new LoungeTextures(this, () => dirty = true, ShouldDeferBackgroundUpload);

            var sharedUiParent = FloatingOverlayHost.ResolveSharedUiParent(owner, null);
            comicHost = new FloatingOverlayHost(
                "Lounge Comic Overlay Host",
                "Lounge Comic Overlay",
                ComicCanvasSize,
                ComicCanvasSize,
                sortingOrderOffset: -10,
                captureLayer: OverlayCaptureLayers.LoungeComic,
                style: owner.Style,
                sharedUiParent: sharedUiParent,
                owner: null,
                compositionDepth: -1,
                maxTextureSize: 2560,
                withFrostedBackground: false);

            // Borderless: no opaque ReaderBackdrop; FloatingOverlayHost clears to Color.clear.
            comicContent = Rect(comicHost.Front, "Comic Content");
            Stretch(comicContent);
            BuildNextChapterPill();
            BuildHintPill();
        }

        void BuildNextChapterPill()
        {
            if (!comicHost?.Front) return;
            nextChapterPillRect = Rect(comicHost.Front, "ComicNextChapterPill");
            nextChapterPillRect.anchorMin = nextChapterPillRect.anchorMax = nextChapterPillRect.pivot = new Vector2(0.5f, 0f);
            nextChapterPillRect.anchoredPosition = new Vector2(0f, 24f);
            nextChapterPillRect.sizeDelta = new Vector2(460f, 54f);
            var bg = RoundedSurface(nextChapterPillRect, NextChapterBackdrop, 27f, true);
            nextChapterButton = AttachButton(nextChapterPillRect, bg);
            nextChapterButton.onClick.AddListener(() =>
            {
                Haptics.Click();
                AdjacentChapter(1);
            });
            nextChapterLabel = Text(nextChapterPillRect, "NextChapterLabel", "", 22f, Color.white, true);
            nextChapterLabel.fontStyle = FontStyles.Bold;
            nextChapterLabel.raycastTarget = false;
            Stretch(nextChapterLabel.rectTransform);
            nextChapterPillRect.gameObject.SetActive(false);
        }

        void UpdateNextChapterPill()
        {
            if (!nextChapterPillRect || !nextChapterLabel) return;
            var next = open && webtoon && Finished ? NextChapterItem : null;
            bool show = next != null;
            if (show)
            {
                string label = "下一话 · " + next.Label + "  →";
                nextChapterLabel.text = label;
                float targetW = Mathf.Clamp(label.Length * 22f + 68f, 280f, 840f);
                nextChapterPillRect.sizeDelta = new Vector2(targetW, 54f);
                nextChapterPillRect.SetAsLastSibling();
            }
            if (nextChapterPillRect.gameObject.activeSelf != show)
                nextChapterPillRect.gameObject.SetActive(show);
            if (hintPillRect)
                hintPillRect.anchoredPosition = new Vector2(0f, show ? 92f : 34f);
        }

        bool ShouldDeferBackgroundUpload(int index)
        {
            if (!slideActive || webtoon) return false;
            // Always let currently visible page(s) upload immediately; defer off-screen prefetches until the 150ms slide finishes.
            return index != page && (!Spread || index != page + 1);
        }

        void BuildHintPill()
        {
            if (!comicHost?.Front) return;
            hintPillRect = Rect(comicHost.Front, "ComicHintPill");
            hintPillRect.anchorMin = hintPillRect.anchorMax = hintPillRect.pivot = new Vector2(0.5f, 0f);
            hintPillRect.anchoredPosition = new Vector2(0f, 34f);
            hintPillRect.sizeDelta = new Vector2(760f, 52f);
            RoundedSurface(hintPillRect, PillBackdrop, 26f, false);
            hintGroup = hintPillRect.gameObject.AddComponent<CanvasGroup>();
            hintGroup.blocksRaycasts = hintGroup.interactable = false;
            hintText = Text(hintPillRect, "HintLabel", "", 22f, InkMuted, true);
            Stretch(hintText.rectTransform);
            hintPillRect.gameObject.SetActive(false);
        }

        internal void ShowHint(string message, float seconds = 2.4f)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (!hintPillRect || !hintText)
            {
                home?.Feedback(message);
                return;
            }
            hintText.text = message;
            float targetW = Mathf.Clamp(message.Length * 24f + 72f, 260f, 980f);
            hintPillRect.sizeDelta = new Vector2(targetW, 52f);
            hintPillRect.anchoredPosition = new Vector2(0f, nextChapterPillRect && nextChapterPillRect.gameObject.activeSelf ? 92f : 34f);
            hintUntil = Time.unscaledTime + Mathf.Max(0.8f, seconds);
            hintGroup.alpha = 1f;
            hintPillRect.SetAsLastSibling();
            hintPillRect.gameObject.SetActive(true);
        }

        static string Pref(LoungeItem item) => "ABPlayer.Lounge." + Hash128.Compute(item.WorkKey);

        Bookmark ReadBookmarkRaw(LoungeItem item)
        {
            if (item == null || network == null || network.Connections.IsPreview) return null;
            try { return JsonUtility.FromJson<Bookmark>(PlayerPrefs.GetString(Pref(item), "")); }
            catch (ArgumentException) { return null; }
        }

        internal (string route, string episode, int page, float ratio)? ReadBookmark(LoungeItem item)
        {
            var mark = ReadBookmarkRaw(item);
            return mark == null ? null : (mark.route, mark.episode, mark.page, mark.ratio);
        }

        void ClearPrefetch()
        {
            prefetchVersion++;
            prefetchingItem = null;
            prefetchedItem = null;
            prefetchedContent = null;
            prefetchedPages?.Dispose();
            prefetchedPages = null;
        }

        void MaybePrefetchNextChapter()
        {
            if (!open || content == null || content.Pages.Count == 0) return;
            bool nearEnd = webtoon
                ? LoungeRules.ComputeWebtoonRemainingHeight(content.Pages.Count, page, ratio, WebtoonHeight) <= ComicViewportH * 3.5f
                : page + (Spread ? 2 : 1) >= content.Pages.Count - 2;
            if (!nearEnd) return;
            var next = NextChapterItem;
            if (next == null || next.Source is not ILoungeComicSource) return;
            if (next == prefetchedItem || next == prefetchingItem) return;
            ClearPrefetch();
            prefetchingItem = next;
            StartCoroutine(PrefetchChapterRoutine(next, prefetchVersion));
        }

        IEnumerator PrefetchChapterRoutine(LoungeItem item, int pfId)
        {
            LoungeChapter result = null;
            yield return ((ILoungeComicSource)item.Source).Open(item, (r, _) => result = r);
            if (pfId != prefetchVersion || !open || result == null || result.Pages.Count == 0)
            {
                if (prefetchingItem == item) prefetchingItem = null;
                yield break;
            }
            prefetchingItem = null;
            prefetchedItem = item;
            prefetchedContent = result;
            prefetchedPages = new LoungeTextures(this);
            prefetchedPages.PrefetchFirst(result.Pages, 2);
        }

        internal void OpenChapter(List<LoungeItem> list, LoungeItem item, bool resume = true, bool end = false, int explicitStartPage = -1)
        {
            if (item == null || item.Source is not ILoungeComicSource) return;
            SavePosition(true);
            bool hitPrefetch = prefetchedItem == item && prefetchedContent != null;
            if (!hitPrefetch)
            {
                if (open) ShowHint("正在加载 " + item.Label + "…", 1.8f);
                else home?.Feedback("正在打开 " + item.Label);
            }
            StartCoroutine(LoadChapter(list ?? new List<LoungeItem> { item }, item, resume, end, explicitStartPage, ++version));
        }

        IEnumerator LoadChapter(List<LoungeItem> list, LoungeItem item, bool resume, bool end, int explicitStartPage, int id)
        {
            LoungeChapter result = null;
            LoungeTextures adoptedPages = null;
            string error = "";
            if (prefetchedItem == item && prefetchedContent != null)
            {
                result = prefetchedContent;
                adoptedPages = prefetchedPages;
                prefetchVersion++;
                prefetchingItem = null;
                prefetchedItem = null;
                prefetchedContent = null;
                prefetchedPages = null;
            }
            else
            {
                yield return ((ILoungeComicSource)item.Source).Open(item, (r, e) => { result = r; error = e; });
            }
            if (id != version)
            {
                adoptedPages?.Dispose();
                yield break;
            }
            if (result == null)
            {
                adoptedPages?.Dispose();
                string msg = string.IsNullOrEmpty(error) ? "章节加载失败" : error;
                if (open) ShowHint(msg, 2.4f);
                else home?.Feedback(msg);
                yield break;
            }
            bool freshEnter = !open;
            bool sameWork = !freshEnter && chapter != null && chapter.WorkKey == item.WorkKey;
            if (adoptedPages == null) ClearPrefetch();
            var savedRaw = ReadBookmarkRaw(item);
            int savedMode = savedRaw != null ? savedRaw.mode : 0;
            LoungeRules.ResolveChapterReadingMode(
                sameWork, mode, webtoon, savedMode, result.Mode,
                out mode, out webtoon, out autoDecided);

            pages.Dispose();
            ClearStereoChapterCaches();
            if (adoptedPages != null)
            {
                pages = adoptedPages;
                pages.SetCallbacks(() => dirty = true, ShouldDeferBackgroundUpload);
            }
            else
            {
                pages = new LoungeTextures(this, () => dirty = true, ShouldDeferBackgroundUpload);
            }
            chapters = list;
            chapter = item;
            content = result;
            knownWebtoonHeightSum = 0f;
            knownWebtoonHeightCount = 0;
            for (int i = 0; i < content.Pages.Count; i++)
            {
                var pf = content.Pages[i];
                if (pf.Width > 0 && pf.Height > 0)
                {
                    knownWebtoonHeightSum += Mathf.Max(1f, ComicSlotWidth * pf.Height / pf.Width);
                    knownWebtoonHeightCount++;
                }
            }

            slideActive = false;
            currentSlideOffset = 0f;
            webtoonVelocity = 0f;
            webtoonJumpRemaining = 0f;
            webtoonEndOverscroll = 0f;
            webtoonStickEndHold = 0f;

            bool match = resume && savedRaw != null && savedRaw.route == item.Route && savedRaw.episode == item.Episode;
            int initial = explicitStartPage >= 0 ? explicitStartPage
                : end ? content.Pages.Count - 1
                : match ? savedRaw.page : 0;
            page = Mathf.Clamp(initial, 0, Math.Max(0, content.Pages.Count - 1));
            ratio = explicitStartPage < 0 && !end && match ? Mathf.Clamp01(savedRaw.ratio) : 0f;
            if (webtoon && end && content.Pages.Count > 0)
            {
                ratio = 1f;
                LoungeRules.StepWebtoonScroll(content.Pages.Count, ref page, ref ratio, 0f, ComicViewportH, WebtoonHeight, out _, out _);
            }
            if (freshEnter) toolbarVisible = false;
            open = true;
            BuildReaderCanvas();
            comicHost.ShowDirect();
            SyncPoseToPanel();
            Changed();
            ToolbarChanged?.Invoke();

            if (freshEnter)
                ShowHint("无边框纯享 · 点中央显隐工具栏 · 左右点/划翻页 · 挥手/B键退出", 2.8f);
            else if (hintPillRect)
                hintPillRect.gameObject.SetActive(false);
        }

        internal void Close(bool notify = true)
        {
            if (!open && comicHost != null && !comicHost.IsOpen) return;
            version++;
            ClearPrefetch();
            SavePosition(true);
            ResetStereo(release: true);
            open = false;
            toolbarVisible = false;
            slideActive = false;
            currentSlideOffset = 0f;
            webtoonVelocity = 0f;
            webtoonJumpRemaining = 0f;
            webtoonEndOverscroll = 0f;
            webtoonStickEndHold = 0f;
            if (hintPillRect) hintPillRect.gameObject.SetActive(false);
            if (nextChapterPillRect) nextChapterPillRect.gameObject.SetActive(false);
            comicHost?.HideDirect();
            if (comicContent) Clear(comicContent);
            pages?.Dispose();
            UIController.GetInstance()?.SetComicViewing(false);
            if (notify) ToolbarChanged?.Invoke();
        }

        internal void SetToolbarVisible(bool show)
        {
            if (!open || toolbarVisible == show) return;
            toolbarVisible = show;
            UIController.GetInstance()?.SetComicViewing(true, toolbarVisible, readerScale);
            ToolbarChanged?.Invoke();
        }

        void SavePosition(bool flush)
        {
            if (chapter == null || !pendingSave || network == null || network.Connections.IsPreview) return;
            pendingSave = false;
            var mark = new Bookmark { route = chapter.Route, episode = chapter.Episode, page = page, ratio = ratio, mode = mode };
            PlayerPrefs.SetString(Pref(chapter), JsonUtility.ToJson(mark));
            if (flush) PlayerPrefs.Save();
            if (network && chapter.Source is ExternalSourceClient.LoungeProvider)
                network.StartCoroutine(((ILoungeComicSource)chapter.Source).Save(chapter, page, ratio, Finished));
        }

        void OnPageTextureLoaded(int index, Texture2D tex)
        {
            if (!tex || content == null || index < 0 || index >= content.Pages.Count) return;
            var f = content.Pages[index];
            bool hadDims = f.Width > 0 && f.Height > 0;
            float oldH = WebtoonHeight(index);
            f.Width = tex.width;
            f.Height = tex.height;
            float newH = WebtoonHeight(index);
            if (!hadDims)
            {
                knownWebtoonHeightSum += newH;
                knownWebtoonHeightCount++;
            }
            if (webtoon)
            {
                int prevPage = page;
                if (index == page && !hadDims && oldH > 0f && newH > 0f)
                    ratio = Mathf.Clamp01((ratio * oldH) / newH);
                LoungeRules.StepWebtoonScroll(content.Pages.Count, ref page, ref ratio, 0f, ComicViewportH, WebtoonHeight, out _, out _);
                if (prevPage != page) ToolbarChanged?.Invoke();
            }
        }

        void Changed()
        {
            OnPageOrModeChangedStereo();
            dirty = true;
            pendingSave = true;
            saveAt = Time.unscaledTime + 0.85f;
            if (content != null)
            {
                pages.Window(content.Pages, page, webtoon, OnPageTextureLoaded);
                MaybePrefetchNextChapter();
            }
        }

        internal void CycleReadingMode()
        {
            if (!open || content == null) return;
            mode = (mode + 1) % 4;
            webtoon = mode == 2 || (mode == 0 && IsLongStrip());
            autoDecided = mode != 0;
            ratio = 0f;
            slideActive = false;
            currentSlideOffset = 0f;
            webtoonVelocity = 0f;
            webtoonJumpRemaining = 0f;
            webtoonEndOverscroll = 0f;
            webtoonStickEndHold = 0f;
            BuildReaderCanvas();
            Changed();
            ToolbarChanged?.Invoke();
        }

        internal string CurrentModeText() => mode switch
        {
            1 => "双页",
            2 => "条漫",
            3 => "单页",
            _ => webtoon ? "自动·条漫" : "自动·双页"
        };

        internal void Zoom(float delta) => SetScale(readerScale + delta);

        internal void SetScale(float next)
        {
            float clamped = Mathf.Clamp(next, 0.65f, 2.20f);
            if (Mathf.Approximately(clamped, readerScale)) return;
            readerScale = clamped;
            SyncPoseToPanel();
            UIController.GetInstance()?.ApplyComicScale(readerScale);
            ToolbarChanged?.Invoke();
        }

        internal void TurnPage(int direction)
        {
            if (!open || content == null || content.Pages.Count == 0 || direction == 0) return;
            if (webtoon)
            {
                if ((direction > 0 && Finished) || (direction < 0 && page == 0 && ratio <= 0f))
                    AdjacentChapter(direction);
                else
                {
                    webtoonVelocity = 0f;
                    webtoonJumpRemaining += direction * ComicViewportH * 0.82f;
                }
                return;
            }
            int prevPage = page;
            int next = page + direction * (Spread ? 2 : 1);
            if (next < 0 && page > 0) next = 0;
            if (next < 0 || next >= content.Pages.Count)
            {
                AdjacentChapter(direction);
                return;
            }
            page = next;
            ratio = 0f;
            lastTurnDirection = direction > 0 ? 1 : -1;
            StartSlideTransition(page - prevPage);
            Changed();
            ToolbarChanged?.Invoke();
        }

        void StartSlideTransition(int pageDelta)
        {
            int sign = LoungeRules.ResolveComicSlideSign(pageDelta, Rtl);
            if (sign == 0) return;
            slideSign = sign;
            slideStartTime = Time.unscaledTime;
            slideActive = true;
            currentSlideOffset = slideSign * SlideDistanceUnits;
        }

        internal void AdjacentChapter(int step)
        {
            if (chapters == null || chapter == null) return;
            int index = chapters.IndexOf(chapter) + step;
            if (index < 0 || index >= chapters.Count)
            {
                ShowHint(step > 0 ? "已经是最后一章" : "已经是第一章", 1.8f);
                return;
            }
            OpenChapter(chapters, chapters[index], false, step < 0);
        }

        internal void HandleThumbstick(Vector2 left, Vector2 right, bool modifierHeld, float dt)
        {
            if (!open || content == null) return;
            Vector2 stick = right.sqrMagnitude >= left.sqrMagnitude ? right : left;
            // Require modifier OR deliberate vertical push (2x horizontal) so flipping pages horizontally never accidentally zooms.
            bool deliberateZoom = modifierHeld
                ? Mathf.Abs(stick.y) > 0.22f
                : (!webtoon && Mathf.Abs(stick.y) > 0.58f && Mathf.Abs(stick.y) > Mathf.Abs(stick.x) * 2.0f);
            if (deliberateZoom)
            {
                Zoom(stick.y * 0.80f * dt);
                return;
            }
            if (webtoon && Mathf.Abs(stick.y) > 0.20f && Mathf.Abs(stick.y) >= Mathf.Abs(stick.x))
            {
                webtoonVelocity = 0f;
                webtoonJumpRemaining = 0f;
                if (stick.y < -0.35f && Finished && NextChapterItem != null)
                {
                    webtoonStickEndHold += dt;
                    if (webtoonStickEndHold >= WebtoonStickEndTriggerSec)
                    {
                        webtoonStickEndHold = 0f;
                        AdjacentChapter(1);
                    }
                    else if (webtoonStickEndHold >= 0.12f)
                    {
                        ShowHint("继续下拉进入下一话：" + NextChapterItem.Label, 0.9f);
                    }
                    return;
                }
                webtoonStickEndHold = 0f;
                ScrollWebtoon(-stick.y * 920f * dt, fromUserInput: false);
                return;
            }
            webtoonStickEndHold = 0f;
            if (Mathf.Abs(stick.x) >= 0.65f)
            {
                if (!stickTurnLatched)
                {
                    stickTurnLatched = true;
                    int dir = stick.x > 0f ? 1 : -1;
                    if (webtoon) AdjacentChapter(dir);
                    else TurnPage(Rtl ? -dir : dir);
                }
            }
            else if (Mathf.Abs(stick.x) < 0.25f)
            {
                stickTurnLatched = false;
            }
        }

        void BuildReaderCanvas()
        {
            if (!comicContent) return;
            Clear(comicContent);
            centerSeamRect = null;

            var hitRect = Rect(comicContent, "ComicHitSurface");
            Stretch(hitRect);
            HitPlate(hitRect);
            var surface = hitRect.gameObject.AddComponent<LoungeComicPointerSurface>();
            pointerSurface = surface;
            surface.DragBeyondTapThresholdPx = LoungeRules.ResolveComicSwipeThresholdPx(
                CurrentCombinedScale(), LoungeRules.ComicTapDragBasePx, LoungeRules.ComicTapDragMinPx);
            surface.OnClickLocal = p =>
            {
                if (p.x < -CenterTapHalfWidth) TurnPage(Rtl && !webtoon ? 1 : -1);
                else if (p.x > CenterTapHalfWidth) TurnPage(Rtl && !webtoon ? -1 : 1);
                else if (!string.IsNullOrEmpty(pages.Error(page))) { pages.Dispose(); Changed(); }
                else SetToolbarVisible(!toolbarVisible);
            };
            surface.OnDragDelta = delta =>
            {
                if (!webtoon) return;
                webtoonJumpRemaining = 0f;
                ScrollWebtoon(delta.y, fromUserInput: true);
                if (Finished && delta.y > 0f)
                {
                    webtoonVelocity = 0f;
                    return;
                }
                float dt = Mathf.Max(0.008f, Time.unscaledDeltaTime);
                float instVel = Mathf.Clamp(delta.y / dt, -2600f, 2600f);
                webtoonVelocity = Mathf.Lerp(webtoonVelocity, instVel, 0.45f);
            };
            surface.OnSwipeEnd = total =>
            {
                if (webtoon)
                {
                    if (Finished && NextChapterItem != null && webtoonEndOverscroll >= WebtoonEndOverscrollTrigger)
                    {
                        webtoonEndOverscroll = 0f;
                        AdjacentChapter(1);
                        return;
                    }
                    webtoonEndOverscroll = 0f;
                    return;
                }
                float swipeThresholdPx = LoungeRules.ResolveComicSwipeThresholdPx(CurrentCombinedScale());
                if (Mathf.Abs(total.x) > swipeThresholdPx)
                    TurnPage((total.x < 0f ? 1 : -1) * (Rtl ? -1 : 1));
            };

            webtoonBackdrop = null;
            if (webtoon)
            {
                var bgRect = Rect(comicContent, "WebtoonBackdrop");
                bgRect.anchorMin = bgRect.anchorMax = bgRect.pivot = new Vector2(.5f, .5f);
                bgRect.anchoredPosition = Vector2.zero;
                bgRect.sizeDelta = new Vector2(ComicSlotWidth, ComicViewportH);
                webtoonBackdrop = Surface(bgRect, WebtoonBackdropColor, false);
                webtoonBackdrop.enabled = false;
            }

            for (int i = 0; i < printed.Length; i++)
            {
                var r = Rect(comicContent, "Page_" + i);
                r.anchorMin = r.anchorMax = r.pivot = new Vector2(.5f, .5f);
                r.anchoredPosition = Vector2.zero;
                r.sizeDelta = new Vector2(40f, 40f);
                var img = r.gameObject.AddComponent<RawImage>();
                img.raycastTarget = false;
                img.enabled = false;
                printed[i] = img;
            }

            if (Spread)
            {
                centerSeamRect = Rect(comicContent, "CenterSeam");
                centerSeamRect.anchorMin = centerSeamRect.anchorMax = centerSeamRect.pivot = new Vector2(.5f, .5f);
                centerSeamRect.anchoredPosition = Vector2.zero;
                centerSeamRect.sizeDelta = new Vector2(3f, ComicViewportH);
                Surface(centerSeamRect, SpineShadowColor, false);
                centerSeamRect.gameObject.SetActive(false);
            }

            statusPillRect = Rect(comicContent, "PageStatusPill");
            statusPillRect.anchorMin = statusPillRect.anchorMax = statusPillRect.pivot = new Vector2(.5f, .5f);
            statusPillRect.anchoredPosition = Vector2.zero;
            statusPillRect.sizeDelta = new Vector2(640f, 72f);
            RoundedSurface(statusPillRect, PillBackdrop, 24f, false);
            pageStatus = Text(statusPillRect, "PageStatus", "", 24f, InkMuted, true);
            Stretch(pageStatus.rectTransform);
            statusPillRect.gameObject.SetActive(false);
            dirty = true;
        }

        float CurrentCombinedScale()
        {
            float worldScale = panelAnchor ? Mathf.Max(0.15f, panelAnchor.lossyScale.x / 0.001f) : LoungeRules.ComicSwipeReferenceScale;
            return worldScale * readerScale;
        }

        void SyncPoseToPanel()
        {
            if (comicHost == null || !panelAnchor) return;
            float worldScale = Mathf.Max(0.15f, panelAnchor.lossyScale.x / 0.001f);
            float combinedScale = worldScale * readerScale;
            if (pointerSurface)
                pointerSurface.DragBeyondTapThresholdPx = LoungeRules.ResolveComicSwipeThresholdPx(
                    combinedScale, LoungeRules.ComicTapDragBasePx, LoungeRules.ComicTapDragMinPx);
            Vector3 pos = panelAnchor.position + panelAnchor.forward * (BehindPanelOffset * worldScale);
            if (Mathf.Abs(currentSlideOffset) > 0.0001f)
                pos += panelAnchor.right * (currentSlideOffset * combinedScale);
            comicHost.SetPose(pos, panelAnchor.rotation, combinedScale);
        }

        bool IsLongStrip()
        {
            var ratios = new List<float>();
            for (int i = page; i < Math.Min(page + 3, content.Pages.Count); i++)
            {
                var tex = pages.Get(i);
                if (tex) ratios.Add((float)tex.height / tex.width);
            }
            return LoungeRules.Webtoon(content.Mode, ratios);
        }

        float WebtoonHeight(int index)
        {
            var f = content.Pages[index];
            if (f.Width > 0 && f.Height > 0) return Mathf.Max(1f, ComicSlotWidth * f.Height / f.Width);
            if (knownWebtoonHeightCount > 0)
                return Mathf.Clamp(knownWebtoonHeightSum / knownWebtoonHeightCount, 360f, ComicViewportH);
            return ComicViewportH;
        }

        void ScrollWebtoon(float delta, bool fromUserInput = false)
        {
            if (content == null || content.Pages.Count == 0 || Mathf.Abs(delta) < 0.01f) return;
            int startPage = page;
            bool wasFinished = Finished;
            float overscroll = LoungeRules.StepWebtoonScroll(
                content.Pages.Count, ref page, ref ratio, delta, ComicViewportH, WebtoonHeight,
                out bool hitStart, out bool hitEnd);
            if (hitStart || hitEnd)
            {
                webtoonVelocity = 0f;
                webtoonJumpRemaining = 0f;
            }
            if (fromUserInput && hitEnd && delta > 0f && NextChapterItem != null)
            {
                webtoonEndOverscroll += overscroll > 0.01f ? overscroll : delta;
                if (webtoonEndOverscroll >= WebtoonEndOverscrollTrigger)
                    ShowHint("松手进入下一话：" + NextChapterItem.Label, 1.0f);
                else if (webtoonEndOverscroll >= 24f)
                    ShowHint("继续上拉进入下一话：" + NextChapterItem.Label, 1.0f);
            }
            else if (delta < -4f)
            {
                webtoonEndOverscroll = 0f;
            }

            bool nowFinished = Finished;
            if (startPage != page || wasFinished != nowFinished)
            {
                Changed();
                ToolbarChanged?.Invoke();
            }
            else
            {
                dirty = true;
                pendingSave = true;
                saveAt = Time.unscaledTime + 0.85f;
                MaybePrefetchNextChapter();
            }
        }

        static Vector2 Fit(Texture tex, float w, float h) =>
            new Vector2(tex.width, tex.height) * Mathf.Min(w / tex.width, h / tex.height);

        void PrintPage(int slot, Texture2D texture, float x, float y, Vector2 size, Rect uv)
        {
            if (!texture || slot < 0 || slot >= printed.Length || !printed[slot]) return;
            var img = printed[slot];
            img.texture = texture;
            img.rectTransform.anchoredPosition = new Vector2(x, y);
            img.rectTransform.sizeDelta = size;
            img.uvRect = uv;
            img.color = Color.white;
            img.enabled = !stereoReady;
        }

        void UpdateAnimations()
        {
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);

            // Hint pill auto-fade.
            if (hintPillRect && hintPillRect.gameObject.activeSelf && hintGroup)
            {
                float remain = hintUntil - Time.unscaledTime;
                if (remain <= 0f) hintPillRect.gameObject.SetActive(false);
                else if (remain < 0.35f) hintGroup.alpha = Mathf.Clamp01(remain / 0.35f);
                else hintGroup.alpha = 1f;
            }

            // Webtoon smooth jump & inertial scroll damping.
            if (webtoon && open && content != null)
            {
                if (Mathf.Abs(webtoonJumpRemaining) > 1f)
                {
                    float step = webtoonJumpRemaining * (1f - Mathf.Exp(-18f * dt));
                    if (Mathf.Abs(step) < 1f) step = webtoonJumpRemaining;
                    webtoonJumpRemaining -= step;
                    ScrollWebtoon(step);
                }
                else if (Mathf.Abs(webtoonVelocity) > 10f)
                {
                    ScrollWebtoon(webtoonVelocity * dt);
                    webtoonVelocity *= Mathf.Exp(-8.5f * dt);
                }
                else
                {
                    webtoonVelocity = 0f;
                }
            }

            // Rigid 90Hz quad translation slide (applied in SyncPoseToPanel with zero RT redraws and zero clipping).
            if (slideActive)
            {
                float t = (Time.unscaledTime - slideStartTime) / SlideDuration;
                if (t >= 1f)
                {
                    slideActive = false;
                    currentSlideOffset = 0f;
                }
                else
                {
                    float ease = LoungeRules.CubicEaseOut(t);
                    currentSlideOffset = slideSign * SlideDistanceUnits * (1f - ease);
                }
            }
        }

        void Update()
        {
            if (pendingSave && Time.unscaledTime >= saveAt) SavePosition(false);
            if (!open || content == null) return;

            if (dirty)
            {
                dirty = false;
                RenderCurrentPages();
            }

            UpdateAnimations();
            if (StereoEnabled) TickStereo();
        }

        void RenderCurrentPages()
        {
            if (!autoDecided && mode == 0)
            {
                bool ready = true;
                for (int i = page; i < Math.Min(page + 3, content.Pages.Count); i++)
                    if (!pages.Get(i) && string.IsNullOrEmpty(pages.Error(i))) ready = false;
                if (ready)
                {
                    autoDecided = true;
                    if (IsLongStrip() != webtoon)
                    {
                        webtoon = !webtoon;
                        if (webtoon) ResetStereo(release: true);
                        BuildReaderCanvas();
                        pages.Window(content.Pages, page, webtoon, OnPageTextureLoaded);
                        ToolbarChanged?.Invoke();
                    }
                }
            }

            string statusMsg = pages.Get(page) ? ""
                : string.IsNullOrEmpty(pages.Error(page)) ? "正在加载高清漫画页…"
                : "图片加载失败（" + pages.Error(page) + "），点击画面中央重试";
            if (statusPillRect && pageStatus)
            {
                bool showStatus = !string.IsNullOrEmpty(statusMsg);
                statusPillRect.gameObject.SetActive(showStatus);
                if (showStatus) pageStatus.text = statusMsg;
            }

            foreach (var image in printed)
            {
                if (!image) continue;
                image.enabled = false;
                image.texture = null;
            }
            if (webtoonBackdrop) webtoonBackdrop.enabled = false;
            if (centerSeamRect) centerSeamRect.gameObject.SetActive(false);

            if (webtoon)
            {
                float top = -ratio * WebtoonHeight(page);
                float stripBegin = float.PositiveInfinity;
                float stripEnd = float.NegativeInfinity;
                int visibleLoaded = 0;
                for (int i = page; i < content.Pages.Count && i < page + printed.Length && top < ComicViewportH; i++)
                {
                    float height = WebtoonHeight(i);
                    float begin = Mathf.Max(0f, top);
                    float end = Mathf.Min(ComicViewportH, top + height);
                    if (end > begin)
                    {
                        if (begin < stripBegin) stripBegin = begin;
                        if (end > stripEnd) stripEnd = end;
                        var tex = pages.Get(i);
                        if (tex)
                        {
                            visibleLoaded++;
                            PrintPage(i - page, tex, 0f, (ComicViewportH - begin - end) * 0.5f,
                                new Vector2(ComicSlotWidth, end - begin),
                                new Rect(0f, 1f - (end - top) / height, 1f, (end - begin) / height));
                        }
                    }
                    top += height;
                }
                if (webtoonBackdrop && stripEnd > stripBegin)
                {
                    webtoonBackdrop.rectTransform.anchoredPosition = new Vector2(0f, (ComicViewportH - stripBegin - stripEnd) * 0.5f);
                    webtoonBackdrop.rectTransform.sizeDelta = new Vector2(ComicSlotWidth, stripEnd - stripBegin);
                    webtoonBackdrop.enabled = true;
                }
                if (statusPillRect && pageStatus)
                {
                    string pageErr = pages.Error(page);
                    string wtStatus = !string.IsNullOrEmpty(pageErr)
                        ? "图片加载失败（" + pageErr + "），点击画面中央重试"
                        : visibleLoaded == 0 ? "正在加载高清漫画页…" : "";
                    bool showWtStatus = !string.IsNullOrEmpty(wtStatus);
                    statusPillRect.gameObject.SetActive(showWtStatus);
                    if (showWtStatus) pageStatus.text = wtStatus;
                }
                UpdateNextChapterPill();
                return;
            }

            UpdateNextChapterPill();

            int slots = Spread ? 2 : 1;
            float maxFittedH = 0f;
            int visibleCount = 0;
            for (int i = 0; i < slots; i++)
            {
                var texture = pages.Get(page + i);
                if (!texture) continue;
                Vector2 fitted = Fit(texture, ComicSlotWidth, ComicViewportH);
                float x = Spread ? ((i == 0) ^ Rtl ? -fitted.x * 0.5f - 2f : fitted.x * 0.5f + 2f) : 0f;
                maxFittedH = Mathf.Max(maxFittedH, fitted.y);
                visibleCount++;
                PrintPage(i, texture, x, 0f, fitted, new Rect(0f, 0f, 1f, 1f));
            }
            if (Spread && visibleCount == 2 && centerSeamRect)
            {
                centerSeamRect.sizeDelta = new Vector2(3f, maxFittedH);
                centerSeamRect.anchoredPosition = Vector2.zero;
                centerSeamRect.gameObject.SetActive(!stereoReady);
            }
        }

        void LateUpdate()
        {
            if (open)
            {
                SyncPoseToPanel();
                if (StereoEnabled) SyncStereoSurfacePose();
            }
        }

        void OnApplicationPause(bool paused)
        {
            if (!paused) return;
            SavePosition(true);
            if (StereoEnabled)
            {
                ResetStereo(release: true);
                RenderCurrentPages();
                ToolbarChanged?.Invoke();
            }
        }

        void OnDestroy()
        {
            Close(notify: false);
            comicHost?.Dispose();
            comicHost = null;
        }
    }
}
