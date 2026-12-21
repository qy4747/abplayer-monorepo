using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Scrollable frosted-glass Multi-P / Episode / File-Part selector popover
    /// using FloatingOverlayHost (Underlay -5, OverlayCaptureLayers.PlaybackPopover,
    /// mutually exclusive with Format / Tone / Subtitle / Danmaku). Works in both Flat and Pano modes.
    /// </summary>
    public sealed class PlaybackPartsPopup : MonoBehaviour
    {
        static readonly Vector2 PanelSize = new(640f, 520f);
        const float PadX = 28f;
        const float HeaderHeight = 76f;
        const float FooterPad = 20f;
        const float RowHeight = 48f;
        const float RowGap = 8f;
        const float RowStep = RowHeight + RowGap;
        const float ListInset = 2f;
        static readonly float ViewportHeight = PanelSize.y - HeaderHeight - FooterPad;
        // Allow a partial row and one spare row on either side of the viewport.
        static readonly int RowCapacity = Mathf.CeilToInt(ViewportHeight / RowStep) + 3;

        sealed class PartRow
        {
            public int Index = -1;
            public RectTransform Rect;
            public TMP_Text Title, Duration;
            public ButtonHoverColorEffect Hover;
        }

        CatalogAppearance cachedStyle;
        MyVulkanSurfacePlugin player;
        VideoPlayerManager manager;
        TopBarPanelView topBar;
        Action<string> feedbackSink;

        FloatingOverlayHost host;
        RectTransform front;
        TMP_Text headingText, countText, emptyHint;
        ScrollRect listScroll;
        RectTransform listContent;

        readonly List<PartRow> rows = new(RowCapacity);
        int firstBoundIndex = -1;

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host?.HitCollider;

        internal void Initialize(CatalogAppearance style, Transform sharedUiParent,
            MyVulkanSurfacePlugin videoPlayer, VideoPlayerManager playerManager,
            TopBarPanelView owner, Action<string> onFeedback = null)
        {
            cachedStyle = style ? style : CatalogAppearance.Active;
            player = videoPlayer;
            manager = playerManager;
            topBar = owner;
            feedbackSink = onFeedback;

            host = new FloatingOverlayHost(
                "Parts popup root", "Parts popup",
                PanelSize, PanelSize,
                sortingOrderOffset: 24,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: cachedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(cachedStyle);
            if (manager) manager.PartsChanged += OnPartsChanged;
        }

        void BuildBody(CatalogAppearance style)
        {
            float w = PanelSize.x;

            headingText = PanelText(front, "Parts heading", "选集与分段", 22f, style.ink);
            headingText.font = style.cardTemplate.Title.font;
            headingText.fontStyle = FontStyles.Bold;
            Box(headingText.rectTransform, PadX, 20f, 220f, 34f);

            countText = PanelText(front, "Parts count", "", 15.5f, style.muted);
            Box(countText.rectTransform, 256f, 25f, 220f, 26f);

            var closeBtn = PillButton(front, "× 关闭", () => { Haptics.Click(); Close(); }, style, false, false, 16.5f);
            closeBtn.name = "关闭";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 18f, 96f, 36f);

            var divider = Rect(front, "Header divider");
            Box(divider, PadX, 64f, w - PadX * 2f, 1.5f);
            Surface(divider, new Color(1f, 1f, 1f, .22f), false, null);

            float viewportW = w - PadX * 2f;
            var viewport = Rect(front, "Parts viewport");
            Box(viewport, PadX, HeaderHeight, viewportW, ViewportHeight);
            Surface(viewport, Color.clear, true);
            var mask = viewport.gameObject.AddComponent<RectMask2D>();
            mask.softness = new Vector2Int(0, 10);

            listScroll = viewport.gameObject.AddComponent<ScrollRect>();
            listScroll.horizontal = false;
            listScroll.vertical = true;
            listScroll.viewport = viewport;
            listScroll.movementType = ScrollRect.MovementType.Clamped;
            listScroll.scrollSensitivity = 40f;

            listContent = Rect(viewport, "Parts list");
            Box(listContent, 0f, 0f, viewportW, ViewportHeight);
            listScroll.content = listContent;
            listScroll.onValueChanged.AddListener(OnScroll);

            emptyHint = PanelText(viewport, "Empty parts hint", "当前视频仅有一个分段", 17f, style.muted, true);
            Stretch(emptyHint.rectTransform);
            emptyHint.gameObject.SetActive(false);
        }

        void OnPartsChanged()
        {
            if (IsOpen) RefreshList(centerSelection: false);
        }

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
            RefreshList(centerSelection: true);
            host.Open(this, player, customAnchor, placeAbove);
        }

        public void Close() => host?.Close(this);

        void LateUpdate()
        {
            if (IsOpen) host.PlaceAtAnchor(player);
        }

        void RefreshList(bool centerSelection)
        {
            int count = manager ? manager.PartCount : 0;
            int activeIndex = manager ? manager.SelectedPartIndex : -1;
            countText.text = count > 1 ? $"当前第 {Mathf.Clamp(activeIndex + 1, 1, count)} / {count} 集" : "单集视频";
            if (manager && manager.ActiveSourceDescriptor?.IsPgc == true)
            {
                var parts = manager.OnlineParts;
                int main = 0;
                while (main < parts.Count && parts[main].PgcSection == "") main++;
                countText.text = main == 0 ? $"共 {count} 条" : main == count ? $"正片 {main} 集" :
                    $"正片 {main} 集 · 附加 {count - main} 条";
            }
            emptyHint.gameObject.SetActive(count == 0);

            // Keep the full scroll range even though only a few buttons exist.
            float height = Mathf.Max(ViewportHeight, ListInset + count * RowStep + 4f);
            listContent.sizeDelta = new Vector2(PanelSize.x - PadX * 2f, height);
            float top = listContent.anchoredPosition.y;
            if (centerSelection)
            {
                listScroll.StopMovement();
                top = ListInset + activeIndex * RowStep + (RowHeight - ViewportHeight) * .5f;
            }
            listContent.anchoredPosition = new Vector2(0f, Mathf.Clamp(top, 0f, height - ViewportHeight));

            int needed = Mathf.Min(count, RowCapacity);
            while (rows.Count < needed) rows.Add(CreateRow());
            for (int i = 0; i < rows.Count; i++)
                rows[i].Rect.gameObject.SetActive(i < needed);
            BindVisibleRows(force: true);
        }

        void OnScroll(Vector2 _)
        {
            if (IsOpen) BindVisibleRows(force: false);
        }

        void BindVisibleRows(bool force)
        {
            if (!manager) return;
            int count = manager.PartCount;
            int firstVisible = Mathf.FloorToInt((listContent.anchoredPosition.y - ListInset) / RowStep);
            int first = Mathf.Clamp(firstVisible - 1, 0, Mathf.Max(0, count - RowCapacity));
            if (!force && first == firstBoundIndex) return;
            firstBoundIndex = first;
            int end = Mathf.Min(first + RowCapacity, count);
            for (int i = first; i < end; i++)
            {
                // A one-row scroll reuses just the departing row. The others stay under the pointer.
                var row = rows[i % RowCapacity];
                if (!force && row.Index == i) continue;
                if (row.Index != i) row.Hover.isHovering = false;
                row.Index = i;
                row.Rect.name = "PartRow_" + (i + 1);
                row.Rect.anchoredPosition = new Vector2(0f, -(ListInset + i * RowStep));
                manager.GetPartSummary(i, out string title, out double seconds);
                bool selected = i == manager.SelectedPartIndex;
                bool timed = seconds > .5;
                row.Title.text = title;
                row.Title.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
                row.Title.color = selected ? new Color32(24, 24, 30, 255) : Color.white;
                row.Title.rectTransform.offsetMax = new Vector2(timed ? -102f : -18f, 0f);
                row.Duration.text = timed ? VideoProgressController.FormatTimeMs((long)(seconds * 1000d)) : "";
                row.Duration.color = selected ? new Color32(50, 50, 62, 230) : cachedStyle.muted;
                row.Hover.startSelected = row.Hover.isSelected = selected;
                row.Hover.RefreshVisual();
            }
        }

        PartRow CreateRow()
        {
            var rect = Rect(listContent, "PartRow");
            Box(rect, 0f, 0f, PanelSize.x - PadX * 2f, RowHeight);
            var button = AttachButton(rect, Surface(rect, Color.clear, true, cachedStyle.Pill));
            var row = new PartRow
            {
                Rect = rect,
                Hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>(),
                Title = PanelText(rect, "Title", "", 16.5f, Color.white),
                Duration = PanelText(rect, "Duration", "", 15f, cachedStyle.muted)
            };
            row.Hover.normalColor = new Color(1f, 1f, 1f, .14f);
            row.Hover.hoverColor = new Color(1f, 1f, 1f, .28f);
            row.Hover.selectedColor = new Color(1f, 1f, 1f, .90f);
            row.Hover.fadeDuration = .10f;
            row.Hover.supportSelection = true;
            Stretch(row.Title.rectTransform);
            row.Title.rectTransform.offsetMin = new Vector2(18f, 0f);
            row.Duration.alignment = TextAlignmentOptions.MidlineRight;
            var duration = row.Duration.rectTransform;
            duration.anchorMin = new Vector2(1f, 0f);
            duration.anchorMax = Vector2.one;
            duration.pivot = new Vector2(1f, .5f);
            duration.anchoredPosition = new Vector2(-16f, 0f);
            duration.sizeDelta = new Vector2(78f, 0f);
            button.onClick.AddListener(() => SelectPart(row.Index, row.Title.text));
            return row;
        }

        void SelectPart(int index, string title)
        {
            if (!manager || !IsOpen) return;
            Haptics.Click();
            // SwitchPart notifies PartsChanged synchronously, even for a pending selection.
            Close();
            if (manager.SwitchPart(index))
            {
                feedbackSink?.Invoke($"正在切换至 {title}");
            }
        }

        void OnDestroy()
        {
            if (manager) manager.PartsChanged -= OnPartsChanged;
            host?.Dispose();
        }
    }
}
