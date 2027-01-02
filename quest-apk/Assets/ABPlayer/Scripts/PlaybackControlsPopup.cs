using System;
using System.Collections.Generic;
using System.Globalization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Frosted-glass Playback Controls popover sharing OverlayCaptureLayers.PlaybackPopover (layer 10,
    /// mutually exclusive with Format/Tone/Subtitle/Danmaku/Parts/Environment/LoungeMusic).
    /// Exposes: Viewing Hand Lock, Hold-Speed tier (1.5x/2.0x/3.0x), A-B Loop (Set A / Set B / Toggle / Clear),
    /// Folder/Series Skip Intro &amp; Outro, and Per-Video Timestamp Bookmarks (Add / Jump / Delete).
    /// </summary>
    public sealed class PlaybackControlsPopup : MonoBehaviour
    {
        static readonly Vector2 PanelSize = new Vector2(680f, 650f);
        const float PadX = 28f;
        const float ControlX = 132f;
        const float ControlWidth = 680f - ControlX - PadX;
        const int BookmarksPerPage = 4;

        static readonly float[] HoldTiers = HoldSpeedStateMachine.SupportedBoostTiers;
        static readonly string[] HoldTierLabels = new string[] { "1.5×", "2.0×", "3.0×" };

        CatalogAppearance cachedStyle;
        MyVulkanSurfacePlugin player;
        TopBarPanelView topBar;
        FloatingOverlayHost host;
        RectTransform front;

        Button lockToggleBtn;
        TMP_Text lockToggleLabel;
        readonly Button[] holdTierButtons = new Button[3];

        Button abSetABtn;
        Button abSetBBtn;
        Button abToggleBtn;
        TMP_Text abToggleLabel;
        Button abClearBtn;
        TMP_Text abStatusText;

        TMP_Text skipScopeText;
        TMP_Text introValText;
        TMP_Text outroValText;
        Button skipResetBtn;

        TMP_Text bookmarksHeaderText;
        Button bookmarkPrevBtn;
        Button bookmarkNextBtn;
        TMP_Text bookmarkPageText;
        RectTransform bookmarkListRoot;
        TMP_Text bookmarkEmptyText;
        readonly List<GameObject> bookmarkRowObjects = new List<GameObject>();

        int bookmarkPage;
        bool initialized;

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host != null ? host.HitCollider : null;

        internal void Initialize(
            CatalogAppearance style,
            Transform sharedUiParent,
            MyVulkanSurfacePlugin videoPlayer,
            TopBarPanelView owner)
        {
            if (initialized) return;
            initialized = true;

            cachedStyle = style ? style : CatalogAppearance.Active;
            player = videoPlayer;
            topBar = owner;

            host = new FloatingOverlayHost(
                "PlaybackControlsPopupRoot",
                "PlaybackControlsPopupFront",
                PanelSize,
                PanelSize,
                sortingOrderOffset: 22,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: cachedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(cachedStyle);

            var ctrl = PlaybackControlsController.Instance;
            if (ctrl) ctrl.StateChanged += RefreshVisuals;
            RefreshVisuals();
        }

        void BuildBody(CatalogAppearance style)
        {
            float w = PanelSize.x;

            // Header
            var heading = PanelText(front, "ControlsHeading", "播放控制", 22f, style.ink);
            if (style.cardTemplate && style.cardTemplate.Title)
                heading.font = style.cardTemplate.Title.font;
            heading.fontStyle = FontStyles.Bold;
            Box(heading.rectTransform, PadX, 18f, 220f, 34f);

            var closeBtn = PillButton(front, "× 关闭", () =>
            {
                Haptics.Click();
                Close();
            }, style, false, false, 16.5f);
            closeBtn.name = "关闭";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 17f, 96f, 36f);

            // Row 1: Viewing Hand / Input Lock (session-only)
            var lockLbl = PanelText(front, "LockLabel", "防误触锁", 17.5f, new Color(1f, 1f, 1f, 0.92f));
            lockLbl.fontStyle = FontStyles.Bold;
            Box(lockLbl.rectTransform, PadX, 72f, 96f, 32f);

            lockToggleBtn = PillButton(front, "开启观影防误触锁（仅本次播放）", () =>
            {
                var ctrl = PlaybackControlsController.Instance;
                if (ctrl)
                {
                    Close();
                    ctrl.ToggleHandLock();
                }
            }, style, false, false, 15.5f);
            lockToggleBtn.name = "防误触锁开关";
            lockToggleLabel = lockToggleBtn.GetComponentInChildren<TMP_Text>(true);
            Box((RectTransform)lockToggleBtn.transform, ControlX, 68f, 310f, 36f);

            var lockHint = PanelText(front, "LockHint", "长按 B/Y 或点解锁键解除", 14.5f, new Color(1f, 1f, 1f, 0.72f));
            Box(lockHint.rectTransform, ControlX + 320f, 74f, ControlWidth - 320f, 26f);

            // Row 2: Hold-Speed boost tier
            var speedLbl = PanelText(front, "HoldSpeedLabel", "长按倍速", 17.5f, new Color(1f, 1f, 1f, 0.92f));
            speedLbl.fontStyle = FontStyles.Bold;
            Box(speedLbl.rectTransform, PadX, 122f, 96f, 32f);

            for (int i = 0; i < HoldTiers.Length; i++)
            {
                float tier = HoldTiers[i];
                string cap = HoldTierLabels[i];
                var btn = PillButton(front, cap, () =>
                {
                    Haptics.Click();
                    PlaybackControlsController.Instance?.SetHoldBoostSpeed(tier);
                }, style, false, false, 15.5f);
                btn.name = "临时倍速_" + cap;
                Box((RectTransform)btn.transform, ControlX + i * 96f, 118f, 86f, 36f);
                holdTierButtons[i] = btn;
            }

            var speedHint = PanelText(front, "HoldSpeedHint", "长按 A/X 或摇杆键生效", 14.5f, new Color(1f, 1f, 1f, 0.72f));
            Box(speedHint.rectTransform, ControlX + 296f, 124f, ControlWidth - 296f, 26f);

            // Divider 1
            AddDivider(168f, w);

            // Row 3: A-B Loop
            var abLbl = PanelText(front, "AbLabel", "A–B 循环", 17.5f, new Color(1f, 1f, 1f, 0.92f));
            abLbl.fontStyle = FontStyles.Bold;
            Box(abLbl.rectTransform, PadX, 184f, 96f, 32f);

            abSetABtn = PillButton(front, "设 A 点", () => PlaybackControlsController.Instance?.SetAbLoopPointA(), style, false, false, 15.5f);
            abSetABtn.name = "设A点";
            Box((RectTransform)abSetABtn.transform, ControlX, 180f, 112f, 36f);

            abSetBBtn = PillButton(front, "设 B 点", () => PlaybackControlsController.Instance?.SetAbLoopPointB(), style, false, false, 15.5f);
            abSetBBtn.name = "设B点";
            Box((RectTransform)abSetBBtn.transform, ControlX + 122f, 180f, 112f, 36f);

            abToggleBtn = PillButton(front, "开启循环", () => PlaybackControlsController.Instance?.ToggleAbLoop(), style, false, false, 15.5f);
            abToggleBtn.name = "切换AB循环";
            abToggleLabel = abToggleBtn.GetComponentInChildren<TMP_Text>(true);
            Box((RectTransform)abToggleBtn.transform, ControlX + 244f, 180f, 154f, 36f);

            abClearBtn = PillButton(front, "清除", () => PlaybackControlsController.Instance?.ClearAbLoop(), style, false, false, 15.5f);
            abClearBtn.name = "清除AB循环";
            Box((RectTransform)abClearBtn.transform, ControlX + 408f, 180f, 112f, 36f);

            abStatusText = PanelText(front, "AbStatus", "未设置循环区间", 15f, new Color(0.76f, 0.92f, 1f, 0.90f));
            Box(abStatusText.rectTransform, ControlX, 222f, ControlWidth, 24f);

            // Divider 2
            AddDivider(256f, w);

            // Row 4: Folder / Series Skip Intro & Outro
            var skipLbl = PanelText(front, "SkipLabel", "自动跳过", 17.5f, new Color(1f, 1f, 1f, 0.92f));
            skipLbl.fontStyle = FontStyles.Bold;
            Box(skipLbl.rectTransform, PadX, 270f, 96f, 30f);

            skipScopeText = PanelText(front, "SkipScope", "作用域：当前目录/剧集", 15f, new Color(1f, 1f, 1f, 0.78f));
            Box(skipScopeText.rectTransform, ControlX, 272f, 380f, 26f);

            skipResetBtn = PillButton(front, "重置", () => PlaybackControlsController.Instance?.ClearSeriesSkip(), style, false, false, 15f);
            skipResetBtn.name = "重置跳过";
            Box((RectTransform)skipResetBtn.transform, w - PadX - 96f, 266f, 96f, 34f);

            // Intro stepper row
            var introLbl = PanelText(front, "IntroLabel", "跳过片头", 16f, new Color(1f, 1f, 1f, 0.88f));
            Box(introLbl.rectTransform, ControlX, 312f, 84f, 32f);

            var introMinus = PillButton(front, "-15s", () => PlaybackControlsController.Instance?.AdjustSeriesSkipIntro(-15), style, false, false, 15f);
            Box((RectTransform)introMinus.transform, ControlX + 90f, 308f, 76f, 34f);

            introValText = PanelText(front, "IntroVal", "0 秒", 16.5f, Color.white, center: true);
            introValText.fontStyle = FontStyles.Bold;
            Box(introValText.rectTransform, ControlX + 172f, 310f, 88f, 30f);

            var introPlus = PillButton(front, "+15s", () => PlaybackControlsController.Instance?.AdjustSeriesSkipIntro(15), style, false, false, 15f);
            Box((RectTransform)introPlus.transform, ControlX + 266f, 308f, 76f, 34f);

            var introHere = PillButton(front, "设为当前位置", OnSetIntroFromCurrent, style, false, false, 14.5f);
            Box((RectTransform)introHere.transform, ControlX + 354f, 308f, 166f, 34f);

            // Outro stepper row
            var outroLbl = PanelText(front, "OutroLabel", "跳过片尾", 16f, new Color(1f, 1f, 1f, 0.88f));
            Box(outroLbl.rectTransform, ControlX, 356f, 84f, 32f);

            var outroMinus = PillButton(front, "-15s", () => PlaybackControlsController.Instance?.AdjustSeriesSkipOutro(-15), style, false, false, 15f);
            Box((RectTransform)outroMinus.transform, ControlX + 90f, 352f, 76f, 34f);

            outroValText = PanelText(front, "OutroVal", "0 秒", 16.5f, Color.white, center: true);
            outroValText.fontStyle = FontStyles.Bold;
            Box(outroValText.rectTransform, ControlX + 172f, 354f, 88f, 30f);

            var outroPlus = PillButton(front, "+15s", () => PlaybackControlsController.Instance?.AdjustSeriesSkipOutro(15), style, false, false, 15f);
            Box((RectTransform)outroPlus.transform, ControlX + 266f, 352f, 76f, 34f);

            var outroHere = PillButton(front, "设为剩余时长", OnSetOutroFromRemaining, style, false, false, 14.5f);
            Box((RectTransform)outroHere.transform, ControlX + 354f, 352f, 166f, 34f);

            // Divider 3
            AddDivider(400f, w);

            // Row 5: Timestamp Bookmarks
            bookmarksHeaderText = PanelText(front, "BookmarkHeader", "时间书签 (0/32)", 17.5f, new Color(1f, 1f, 1f, 0.92f));
            bookmarksHeaderText.fontStyle = FontStyles.Bold;
            Box(bookmarksHeaderText.rectTransform, PadX, 414f, 210f, 32f);

            var addBmBtn = PillButton(front, "＋ 添加当前时间", () =>
            {
                PlaybackControlsController.Instance?.AddBookmarkAtCurrentTime();
            }, style, false, false, 15.5f);
            addBmBtn.name = "添加书签";
            Box((RectTransform)addBmBtn.transform, ControlX + 128f, 410f, 184f, 36f);

            bookmarkPrevBtn = PillButton(front, "‹", () => StepBookmarkPage(-1), style, false, false, 18f);
            Box((RectTransform)bookmarkPrevBtn.transform, w - PadX - 150f, 410f, 42f, 36f);

            bookmarkPageText = PanelText(front, "BookmarkPage", "1/1", 15f, new Color(1f, 1f, 1f, 0.80f), center: true);
            Box(bookmarkPageText.rectTransform, w - PadX - 104f, 414f, 58f, 28f);

            bookmarkNextBtn = PillButton(front, "›", () => StepBookmarkPage(1), style, false, false, 18f);
            Box((RectTransform)bookmarkNextBtn.transform, w - PadX - 42f, 410f, 42f, 36f);

            bookmarkListRoot = Rect(front, "BookmarkList");
            Box(bookmarkListRoot, PadX, 456f, w - PadX * 2f, 176f);

            bookmarkEmptyText = PanelText(bookmarkListRoot, "BookmarkEmpty", "暂无时间戳书签，点击上方添加当前时间点", 15.5f, new Color(1f, 1f, 1f, 0.62f), center: true);
            Stretch(bookmarkEmptyText.rectTransform);
        }

        void AddDivider(float y, float panelWidth)
        {
            var div = Rect(front, "Divider_" + ((int)y).ToString(CultureInfo.InvariantCulture));
            Box(div, PadX, y, panelWidth - PadX * 2f, 1.5f);
            Surface(div, new Color(1f, 1f, 1f, 0.20f), hit: false, sprite: null);
        }

        void OnSetIntroFromCurrent()
        {
            var ctrl = PlaybackControlsController.Instance;
            var pl = player ? player : MyVulkanSurfacePlugin.Instance;
            if (!ctrl || !pl || !pl.HasFrame) return;
            int sec = (int)Math.Round(pl.EffectivePositionMs / 1000.0);
            ctrl.SetSeriesSkip(sec, ctrl.CurrentSeriesSkip != null ? ctrl.CurrentSeriesSkip.OutroSeconds : 0);
        }

        void OnSetOutroFromRemaining()
        {
            var ctrl = PlaybackControlsController.Instance;
            var pl = player ? player : MyVulkanSurfacePlugin.Instance;
            if (!ctrl || !pl || !pl.HasFrame || pl.currentTrackedDurationMs <= 0L) return;
            long remMs = Math.Max(0L, pl.currentTrackedDurationMs - pl.EffectivePositionMs);
            int sec = (int)Math.Round(remMs / 1000.0);
            ctrl.SetSeriesSkip(ctrl.CurrentSeriesSkip != null ? ctrl.CurrentSeriesSkip.IntroSeconds : 0, sec);
        }

        void StepBookmarkPage(int delta)
        {
            var ctrl = PlaybackControlsController.Instance;
            int count = ctrl != null ? ctrl.CurrentBookmarks.Count : 0;
            int totalPages = Math.Max(1, (count + BookmarksPerPage - 1) / BookmarksPerPage);
            int next = Math.Max(0, Math.Min(totalPages - 1, bookmarkPage + delta));
            if (next == bookmarkPage) return;
            bookmarkPage = next;
            Haptics.Click();
            RebuildBookmarkRows();
        }

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
            var ctrl = PlaybackControlsController.Instance;
            if (ctrl)
            {
                ctrl.StateChanged -= RefreshVisuals;
                ctrl.StateChanged += RefreshVisuals;
            }
            RefreshVisualsCore();
            host.Open(this, player ? player : MyVulkanSurfacePlugin.Instance, customAnchor, placeAbove);
        }

        public bool Close()
        {
            return host != null && host.Close(this);
        }

        public void Toggle(Transform customAnchor = null, bool placeAbove = false)
        {
            if (IsOpen) Close();
            else Open(customAnchor, placeAbove);
        }

        void RefreshVisuals()
        {
            if (!initialized || !IsOpen) return;
            RefreshVisualsCore();
        }

        void RefreshVisualsCore()
        {
            if (!initialized) return;
            var ctrl = PlaybackControlsController.Instance;
            bool locked = ctrl && ctrl.IsHandLocked;

            if (lockToggleBtn) SetPillSelected(lockToggleBtn, locked);
            if (lockToggleLabel)
                lockToggleLabel.text = locked ? "防误触锁已开 · 点此解锁" : "开启观影防误触锁（仅本次播放）";

            float activeTier = ctrl ? ctrl.HoldBoostSpeed : HoldSpeedStateMachine.DefaultBoostSpeed;
            for (int i = 0; i < holdTierButtons.Length; i++)
            {
                if (holdTierButtons[i])
                    SetPillSelected(holdTierButtons[i], Math.Abs(HoldTiers[i] - activeTier) < 0.05f);
            }

            var ab = ctrl != null ? ctrl.AbLoop : null;
            bool hasA = ab != null && ab.HasPointA;
            bool hasB = ab != null && ab.HasPointB;
            bool abOn = ab != null && ab.Enabled && ab.IsValidRange;
            if (abSetABtn) SetPillSelected(abSetABtn, hasA);
            if (abSetBBtn) SetPillSelected(abSetBBtn, hasB);
            if (abToggleBtn) SetPillSelected(abToggleBtn, abOn);
            if (abToggleLabel) abToggleLabel.text = abOn ? "暂停循环" : "开启循环";
            if (abStatusText)
            {
                if (ab == null || (!hasA && !hasB))
                    abStatusText.text = "未设置循环区间";
                else if (ab.IsValidRange)
                    abStatusText.text = ctrl.FormatAbRange() + (abOn ? (ab.IsSuppressedByManualSeekOutside ? "（手动拖出区间，暂不回跳）" : "（循环中）") : "（已暂停）");
                else
                    abStatusText.text = "已设单点：" + ctrl.FormatAbRange();
            }

            int introSec = ctrl != null && ctrl.CurrentSeriesSkip != null ? ctrl.CurrentSeriesSkip.IntroSeconds : 0;
            int outroSec = ctrl != null && ctrl.CurrentSeriesSkip != null ? ctrl.CurrentSeriesSkip.OutroSeconds : 0;
            if (skipScopeText)
            {
                string label = ctrl != null && !string.IsNullOrEmpty(ctrl.CurrentSeriesLabel) ? ctrl.CurrentSeriesLabel : "当前目录/剧集";
                skipScopeText.text = "作用域：" + label + "（长视频自动生效）";
            }
            if (introValText) introValText.text = introSec.ToString(CultureInfo.InvariantCulture) + " 秒";
            if (outroValText) outroValText.text = outroSec.ToString(CultureInfo.InvariantCulture) + " 秒";

            RebuildBookmarkRows();
        }

        void RebuildBookmarkRows()
        {
            for (int i = 0; i < bookmarkRowObjects.Count; i++)
            {
                if (bookmarkRowObjects[i]) Destroy(bookmarkRowObjects[i]);
            }
            bookmarkRowObjects.Clear();

            var ctrl = PlaybackControlsController.Instance;
            var list = ctrl != null ? ctrl.CurrentBookmarks : null;
            int count = list != null ? list.Count : 0;

            if (bookmarksHeaderText)
                bookmarksHeaderText.text = "时间书签 (" + count.ToString(CultureInfo.InvariantCulture) + "/" +
                                           TimestampBookmarkRules.MaxBookmarksPerVideo.ToString(CultureInfo.InvariantCulture) + ")";

            int totalPages = Math.Max(1, (count + BookmarksPerPage - 1) / BookmarksPerPage);
            if (bookmarkPage >= totalPages) bookmarkPage = totalPages - 1;
            if (bookmarkPage < 0) bookmarkPage = 0;

            bool showPager = totalPages > 1;
            if (bookmarkPrevBtn)
            {
                bookmarkPrevBtn.gameObject.SetActive(showPager);
                bookmarkPrevBtn.interactable = bookmarkPage > 0;
            }
            if (bookmarkNextBtn)
            {
                bookmarkNextBtn.gameObject.SetActive(showPager);
                bookmarkNextBtn.interactable = bookmarkPage < totalPages - 1;
            }
            if (bookmarkPageText)
            {
                bookmarkPageText.gameObject.SetActive(showPager);
                bookmarkPageText.text = (bookmarkPage + 1).ToString(CultureInfo.InvariantCulture) + "/" + totalPages.ToString(CultureInfo.InvariantCulture);
            }

            if (bookmarkEmptyText) bookmarkEmptyText.gameObject.SetActive(count == 0);
            if (count == 0 || !bookmarkListRoot || !cachedStyle) return;

            float rowWidth = PanelSize.x - PadX * 2f;
            int startIdx = bookmarkPage * BookmarksPerPage;
            int endIdx = Math.Min(count, startIdx + BookmarksPerPage);

            for (int i = startIdx; i < endIdx; i++)
            {
                int capturedIndex = i;
                var bm = list[i];
                int slot = i - startIdx;
                float y = slot * 44f;

                var row = Rect(bookmarkListRoot, "BookmarkRow_" + i.ToString(CultureInfo.InvariantCulture));
                Box(row, 0f, y, rowWidth, 38f);
                bookmarkRowObjects.Add(row.gameObject);

                string timeStr = TimestampBookmarkRules.FormatTimestampMs(bm.PositionMs);
                string caption = timeStr + "   " + (bm.Label ?? "");
                var jumpBtn = PillButton(row, caption, () =>
                {
                    PlaybackControlsController.Instance?.JumpToBookmark(capturedIndex);
                }, cachedStyle, false, false, 15.5f);
                var jumpTxt = jumpBtn.GetComponentInChildren<TMP_Text>(true);
                if (jumpTxt)
                {
                    jumpTxt.alignment = TextAlignmentOptions.MidlineLeft;
                    jumpTxt.rectTransform.offsetMin = new Vector2(16f, 0f);
                    jumpTxt.rectTransform.offsetMax = new Vector2(-12f, 0f);
                }
                Box((RectTransform)jumpBtn.transform, 0f, 0f, rowWidth - 78f, 38f);

                var delBtn = PillButton(row, "删除", () =>
                {
                    PlaybackControlsController.Instance?.RemoveBookmarkAt(capturedIndex);
                }, cachedStyle, false, false, 14.5f);
                Box((RectTransform)delBtn.transform, rowWidth - 68f, 0f, 68f, 38f);
            }
        }

        void OnDestroy()
        {
            var ctrl = PlaybackControlsController.Instance;
            if (ctrl) ctrl.StateChanged -= RefreshVisuals;
            host?.Dispose();
            host = null;
        }
    }
}
