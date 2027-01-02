using System;
using System.Collections.Generic;
using System.Linq;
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
        const float TabHeight = 50f;
        const float FooterPad = 60f;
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
        TMP_Text headingText, countText, emptyHint, switchHintText;
        Button order, partSwitchModeButton;
        RectTransform tabs;
        readonly List<(string name, List<int> indices)> sections = new();
        int sectionIndex, latestTrailer;
        List<int> SectionParts => sections.Count > 0 ? sections[sectionIndex].indices : null;
        int DisplayCount => SectionParts?.Count ?? (manager ? manager.PartCount : 0);
        bool descending;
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
            VideoPlayerManager.PreferPartSwitchChanged += RefreshPartSwitchModeButton;
        }

        void BuildBody(CatalogAppearance style)
        {
            float w = PanelSize.x;

            headingText = PanelText(front, "Parts heading", "选集与分段", 22f, style.ink);
            headingText.font = style.cardTemplate.Title.font;
            headingText.fontStyle = FontStyles.Bold;
            Box(headingText.rectTransform, PadX, 20f, 136f, 34f);

            countText = PanelText(front, "Parts count", "", 15.5f, style.muted);
            Box(countText.rectTransform, 168f, 25f, 216f, 26f);

            order = PillButton(front, "倒序", () =>
            {
                Haptics.Click();
                descending = !descending;
                listScroll.StopMovement();
                listContent.anchoredPosition = Vector2.zero;
                RefreshList(centerSelection: false);
            }, style, false, false, 16.5f);
            order.name = "选集排序";
            Box((RectTransform)order.transform, w - PadX - 216f, 18f, 108f, 36f);

            var closeBtn = PillButton(front, "× 关闭", () => { Haptics.Click(); Close(); }, style, false, false, 16.5f);
            closeBtn.name = "关闭";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 18f, 96f, 36f);

            var divider = Rect(front, "Header divider");
            Box(divider, PadX, 64f, w - PadX * 2f, 1.5f);
            Surface(divider, new Color(1f, 1f, 1f, .22f), false, null);

            float viewportW = w - PadX * 2f;
            tabs = Rect(front, "Episode sections");
            Box(tabs, PadX, HeaderHeight, viewportW, TabHeight);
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

            var footerDivider = Rect(front, "Footer divider");
            Box(footerDivider, PadX, PanelSize.y - FooterPad + 4f, viewportW, 1.5f);
            Surface(footerDivider, new Color(1f, 1f, 1f, .16f), false, null);

            switchHintText = PanelText(front, "Parts switch hint", "滑动 / 快捷下一个", 16f, style.muted);
            Box(switchHintText.rectTransform, PadX, PanelSize.y - FooterPad + 14f, 340f, 34f);

            partSwitchModeButton = PillButton(front, "优先切分集：开", () =>
            {
                Haptics.Click();
                string scope = manager ? manager.CurrentPartSwitchScope : TaskPlaylistRules.GlobalPartSwitchScope;
                string scopeLabel = TaskPlaylistRules.ResolvePartSwitchScopeLabel(scope);
                bool next = !VideoPlayerManager.GetPreferPartSwitchForScope(scope);
                VideoPlayerManager.SetPreferPartSwitchForScope(scope, next);
                RefreshPartSwitchModeButton();
                feedbackSink?.Invoke(next
                    ? $"{scopeLabel}切集已记住：优先分集内"
                    : $"{scopeLabel}切集已记住：直接切列表下一部");
            }, style, VideoPlayerManager.PreferPartSwitch, false, 16f);
            partSwitchModeButton.name = "TogglePartsSwitchMode";
            Box((RectTransform)partSwitchModeButton.transform, w - PadX - 196f, PanelSize.y - FooterPad + 14f, 196f, 34f);
            RefreshPartSwitchModeButton();
        }

        void RefreshPartSwitchModeButton()
        {
            if (!partSwitchModeButton) return;
            string scope = manager ? manager.CurrentPartSwitchScope : TaskPlaylistRules.GlobalPartSwitchScope;
            string scopeLabel = TaskPlaylistRules.ResolvePartSwitchScopeLabel(scope);
            bool enabled = VideoPlayerManager.GetPreferPartSwitchForScope(scope);
            if (switchHintText)
                switchHintText.text = scope == TaskPlaylistRules.GlobalPartSwitchScope
                    ? "滑动 / 快捷下一个"
                    : $"{scopeLabel} · 滑动 / 下一个（分区记忆）";
            SetPillSelected(partSwitchModeButton, enabled);
            var label = partSwitchModeButton.GetComponentInChildren<TMP_Text>(true);
            if (label) label.text = enabled ? "优先切分集：开" : "优先切分集：关";
        }

        void OnPartsChanged()
        {
            if (IsOpen) RefreshParts(opening: false);
        }

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
            RefreshPartSwitchModeButton();
            RefreshParts(opening: true);
            host.Open(this, player, customAnchor, placeAbove);
        }

        public void Close() => host?.Close(this);

        void LateUpdate()
        {
            if (IsOpen) host.PlaceAtAnchor(player);
        }

        void RefreshParts(bool opening)
        {
            string selected = !opening && sections.Count > 0 ? sections[sectionIndex].name : null;
            sections.Clear();
            latestTrailer = -1;
            if (manager && manager.ActiveSourceDescriptor?.IsPgc == true)
            {
                // Group source indices only. Playback and resume still use the original episode order.
                var parts = manager.OnlineParts;
                int active = manager.SelectedPartIndex;
                if (selected == null && active >= 0 && active < parts.Count) selected = parts[active].PgcSection;
                foreach (var group in Enumerable.Range(0, parts.Count).GroupBy(i => parts[i].PgcSection ?? ""))
                {
                    var indices = group.Key == "预告"
                        ? group.OrderByDescending(i => parts[i].PgcPublishTime).ThenByDescending(i => parts[i].EpisodeId).ToList()
                        : group.ToList();
                    if (group.Key == "预告") latestTrailer = indices[0];
                    sections.Add((group.Key, indices));
                }
                if (latestTrailer >= 0 && sections[0].name == "") sections[0].indices.Add(latestTrailer);
                sectionIndex = Mathf.Max(0, sections.FindIndex(s => s.name == selected));
            }
            RefreshList(centerSelection: opening);
        }

        void RefreshTabs()
        {
            Clear(tabs);
            bool show = sections.Count > 1;
            float offset = show ? TabHeight : 0f;
            Box(listScroll.viewport, PadX, HeaderHeight + offset, tabs.rect.width, ViewportHeight - offset);
            if (!show) return;

            bool paged = sections.Count > 6;
            int first = paged ? sectionIndex / 4 * 4 : 0;
            int count = paged ? Mathf.Min(4, sections.Count - first) : sections.Count;
            float inset = paged ? 52f : 0f;
            float step = (tabs.rect.width - 2f * inset + 8f) / count;
            void Tab(string caption, int target, float x, float width)
            {
                var button = PillButton(tabs, caption, () =>
                {
                    Haptics.Click();
                    sectionIndex = target;
                    RefreshList(centerSelection: true);
                }, cachedStyle, target == sectionIndex, fontSize: 16f);
                button.name = "选集分类_" + caption;
                Box((RectTransform)button.transform, x, 0f, width, 38f);
            }
            if (first > 0) Tab("◀", first - 1, 0f, 44f);
            for (int i = 0; i < count; i++)
            {
                string name = sections[first + i].name;
                Tab(name == "" ? "正片" : name, first + i, inset + step * i, step - 8f);
            }
            if (first + count < sections.Count) Tab("▶", first + count, tabs.rect.width - 44f, 44f);
        }

        int MapOrder(int i) => descending && order.gameObject.activeSelf && i >= 0 ? DisplayCount - 1 - i : i;

        void RefreshList(bool centerSelection)
        {
            RefreshTabs();
            int count = DisplayCount;
            int activeIndex = manager ? manager.SelectedPartIndex : -1;
            countText.text = count > 1 ? $"当前第 {Mathf.Clamp(activeIndex + 1, 1, count)} / {count} 集" : "单集视频";
            if (SectionParts != null)
            {
                activeIndex = SectionParts.IndexOf(activeIndex);
                string name = sections[sectionIndex].name;
                countText.text = name != "" ? $"{name} · {count} 条" :
                    latestTrailer < 0 ? $"正片 {count} 集" : $"正片 {count - 1} 集 · 最新预告";
            }
            order.gameObject.SetActive(manager && manager.ActiveSourceDescriptor?.Source == "bilibili" && count > 1);
            order.GetComponentInChildren<TMP_Text>(true).text = descending ? "恢复正序" : "倒序查看";
            emptyHint.gameObject.SetActive(count == 0);

            // Keep the full scroll range even though only a few buttons exist.
            float viewportHeight = listScroll.viewport.rect.height;
            float height = Mathf.Max(viewportHeight, ListInset + count * RowStep + 4f);
            listContent.sizeDelta = new Vector2(PanelSize.x - PadX * 2f, height);
            float top = listContent.anchoredPosition.y;
            if (centerSelection)
            {
                listScroll.StopMovement();
                top = ListInset + MapOrder(activeIndex) * RowStep + (RowHeight - viewportHeight) * .5f;
            }
            listContent.anchoredPosition = new Vector2(0f, Mathf.Clamp(top, 0f, height - viewportHeight));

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

        internal void ScrollBy(float delta)
        {
            listScroll.StopMovement();
            float limit = listContent.rect.height - listScroll.viewport.rect.height;
            listContent.anchoredPosition = new Vector2(0f, Mathf.Clamp(listContent.anchoredPosition.y + delta, 0f, limit));
        }

        void BindVisibleRows(bool force)
        {
            if (!manager) return;
            int count = DisplayCount;
            int firstVisible = Mathf.FloorToInt((listContent.anchoredPosition.y - ListInset) / RowStep);
            int first = Mathf.Clamp(firstVisible - 1, 0, Mathf.Max(0, count - RowCapacity));
            if (!force && first == firstBoundIndex) return;
            firstBoundIndex = first;
            int end = Mathf.Min(first + RowCapacity, count);
            for (int i = first; i < end; i++)
            {
                // A one-row scroll reuses just the departing row. The others stay under the pointer.
                var row = rows[i % RowCapacity];
                int position = MapOrder(i);
                int index = SectionParts?[position] ?? position;
                if (!force && row.Index == index) continue;
                if (row.Index != index) row.Hover.isHovering = false;
                row.Index = index;
                row.Rect.name = "PartRow_" + (index + 1);
                row.Rect.anchoredPosition = new Vector2(0f, -(ListInset + i * RowStep));
                manager.GetPartSummary(index, out string title, out double seconds);
                bool selected = index == manager.SelectedPartIndex;
                bool timed = seconds > .5;
                row.Title.text = index == latestTrailer ? "最新" + title : title;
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
            VideoPlayerManager.PreferPartSwitchChanged -= RefreshPartSwitchModeButton;
            host?.Dispose();
        }
    }
}
