using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    public class OptimizedLoopVerticalScrollRect : ABPlayer.LoopVerticalScrollRect
    {
        public bool recycleCellsInPlace;
        // True in-place sibling rotation: moves exiting cards directly to the entering edge
        // without SetParent or SetActive(false/true) cascades across 50+ child components per row.
        public bool reuseSiblingsInPlace;
        // Thumbnail-heavy lists can opt out of the catalog's one-row overscan.
        public bool visibleRowsOnly;
        public bool avoidSynchronousCanvasRebuild;
        public float extraTopVirtualizationExtent;
        public float extraBottomVirtualizationExtent;
        private LayoutGroup layout;
        private int topPadding, bottomPadding, columns;
        private float rowStride;
        private bool windowed;

        public override void RefillCells(int startItem = 0, bool fillViewRect = false, float contentOffset = 0f)
        {
            ClearCells();
            if (!Application.isPlaying || !recycleCellsInPlace || prefabSource == null || !ConfigureWindow())
            {
                base.RefillCells(startItem, fillViewRect, contentOffset);
                return;
            }
            windowed = true;
            PositionWindow(startItem, contentOffset);
            UpdateWindow(true);
        }

        // An inline playlist keeps the same viewport and card pool as its parent.
        internal bool TryReplaceWindow(float contentOffset)
        {
            if (!windowed || !reuseSiblingsInPlace || m_Dragging || !m_Content || !viewRect ||
                layout is not CatalogGridLayout cards || cards.Waterfall ||
                !ReadWindowMetrics(cards, out int cols, out float stride) ||
                cols != columns || !Mathf.Approximately(stride, rowStride)) return false;
            PositionWindow(0, contentOffset);
            UpdateWindow(false, refreshExisting: true);
            return true;
        }

        void PositionWindow(int startItem, float contentOffset)
        {
            var pos = m_Content.anchoredPosition;
            float spacing = layout is GridLayoutGroup grid ? grid.spacing.y : ((VerticalLayoutGroup)layout).spacing;
            float contentHeight = topPadding + bottomPadding + Mathf.Max(0, RowCount * rowStride - spacing);
            float start = startItem / columns * rowStride;
            if (layout is CatalogGridLayout cards && cards.Waterfall)
            {
                contentHeight = cards.TotalHeight;
                start = cards.Top(startItem);
            }
            pos.y = Mathf.Clamp(start + contentOffset, 0, Mathf.Max(0, contentHeight - viewRect.rect.height));
            m_Content.anchoredPosition = pos;
            m_Velocity = Vector2.zero;
        }

        bool ConfigureWindow()
        {
            if (!m_Content || !viewRect || totalCount < 0) return false;
            var group = m_Content.GetComponent<LayoutGroup>();
            if (!ReadWindowMetrics(group, out columns, out rowStride)) return false;
            layout = group;
            topPadding = group.padding.top;
            bottomPadding = group.padding.bottom;
            return rowStride > 0;
        }

        bool ReadWindowMetrics(LayoutGroup group, out int cols, out float stride)
        {
            cols = 1;
            stride = 0f;
            if (group is GridLayoutGroup grid && grid.constraint == GridLayoutGroup.Constraint.FixedColumnCount &&
                grid.startAxis == GridLayoutGroup.Axis.Horizontal && grid.startCorner == GridLayoutGroup.Corner.UpperLeft)
            {
                cols = Mathf.Max(1, grid.constraintCount);
                stride = grid.cellSize.y + grid.spacing.y;
                return stride > 0f;
            }
            if (group is VerticalLayoutGroup list && prefabSource is BaseLoopScrollDataSource source && source.TemplateHeight > 0)
            {
                cols = 1;
                stride = source.TemplateHeight + list.spacing;
                return stride > 0f;
            }
            return false;
        }

        int RowCount => (totalCount + columns - 1) / columns;

        internal static float LastFrameUpdateWindowMs;
        internal static int LastFrameUpdateWindowId;

#if ABPLAYER_PICO
        internal static (int first, int end) CatalogRows(float y, float extent, float stride, int rows)
        {
            // Split the extra stride around the viewport so rounding the window
            // start by half a stride cannot expose an unbound row at either edge.
            int span = Mathf.Min(rows, Mathf.CeilToInt(extent / stride) + 1);
            float spare = (span * stride - extent) * .5f;
            int first = Mathf.Clamp(Mathf.RoundToInt((y - spare) / stride), 0, rows - span);
            return (first, first + span);
        }
#endif

        void UpdateWindow(bool force, bool refreshExisting = false, bool deferLayout = false)
        {
            long sw0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var cards = layout as CatalogGridLayout;
            bool waterfall = cards && cards.Waterfall;
            if (!waterfall && rowStride <= 0f) return;
            float y = m_Content.anchoredPosition.y - topPadding;
            int rows = RowCount;
            int overscan = visibleRowsOnly ? 0 : 1;
            float gap = visibleRowsOnly && layout is GridLayoutGroup grid ? grid.spacing.y : 0f;
            int firstRow = waterfall ? 0 : Mathf.Clamp(Mathf.FloorToInt((y + gap - extraTopVirtualizationExtent) / rowStride) - overscan, 0, Mathf.Max(0, rows - 1));
            int endRow = waterfall ? 0 : Mathf.Clamp(Mathf.CeilToInt((y + viewRect.rect.height + extraBottomVirtualizationExtent) / rowStride) + overscan, firstRow, rows);
#if ABPLAYER_PICO
            if (!waterfall && !visibleRowsOnly && cards && CatalogHomeView.Instance?.Grid == this)
            {
                float extent = viewRect.rect.height + extraTopVirtualizationExtent + extraBottomVirtualizationExtent;
                (firstRow, endRow) = CatalogRows(y - extraTopVirtualizationExtent, extent, rowStride, rows);
            }
#endif
            int first = firstRow * columns;
            int end = Mathf.Min(totalCount, endRow * columns);
            if (waterfall)
            {
                cards.Window(y, viewRect.rect.height, out first, out end);
                cards.First = first;
            }
            if (!force && !refreshExisting && first == itemTypeStart && end == itemTypeEnd) return;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            var trace = FieldDebug.PicoFieldTrace.Current;
            double start = trace != null ? Time.realtimeSinceStartupAsDouble : 0;
#endif

            int existingStart = itemTypeStart;
            int existingEnd = itemTypeEnd;
#if ABPLAYER_PICO
            int prefetchStart = first < existingStart && first >= columns ? first - columns : end;
            if (cards && !waterfall && end > first && CatalogHomeView.Instance is { Source: "bilibili" } home && home.Grid == this)
                SubtitleFont.PrepareCatalogGlyphs(home.State.Items, first, end,
                    existingStart, refreshExisting ? existingStart : existingEnd);
#endif
            if (reuseSiblingsInPlace && m_Content.childCount > 0 && end > first)
            {
                // Rotate existing children in-place without SetParent or SetActive toggles.
                if (first >= itemTypeEnd || end <= itemTypeStart)
                {
                    // Large jump with no overlap: reuse every active child directly in-place.
                    int need = end - first;
                    while (m_Content.childCount > need)
                        prefabSource.ReturnObject(m_Content.GetChild(m_Content.childCount - 1));
                    int reused = m_Content.childCount;
                    for (int i = 0; i < reused; i++)
                        ProvideCellData(m_Content.GetChild(i), first + i);
                    itemTypeStart = first;
                    itemTypeEnd = first + reused;
                    existingStart = existingEnd = first;
                    while (itemTypeEnd < end) BindCell(itemTypeEnd++, false);
                }
                else
                {
                    // Scrolling down: rotate exiting top cards straight to the bottom edge.
                    while (itemTypeStart < first && itemTypeEnd < end && m_Content.childCount > 0)
                    {
                        var child = m_Content.GetChild(0);
                        child.SetAsLastSibling();
                        itemTypeStart++;
                        int newIdx = itemTypeEnd++;
                        ProvideCellData(child, newIdx);
                    }
                    // Scrolling up: rotate exiting bottom cards straight to the top edge.
                    while (itemTypeEnd > end && itemTypeStart > first && m_Content.childCount > 0)
                    {
                        var child = m_Content.GetChild(m_Content.childCount - 1);
                        child.SetAsFirstSibling();
                        itemTypeEnd--;
                        int newIdx = --itemTypeStart;
                        ProvideCellData(child, newIdx);
                    }
                    while (itemTypeStart < first && m_Content.childCount > 0)
                    {
                        prefabSource.ReturnObject(m_Content.GetChild(0));
                        itemTypeStart++;
                    }
                    while (itemTypeEnd > end && m_Content.childCount > 0)
                    {
                        prefabSource.ReturnObject(m_Content.GetChild(m_Content.childCount - 1));
                        itemTypeEnd--;
                    }
                    existingStart = Mathf.Max(existingStart, first);
                    existingEnd = Mathf.Min(existingEnd, end);
                    if (m_Content.childCount == 0)
                    {
                        itemTypeStart = itemTypeEnd = first;
                        existingStart = existingEnd = first;
                    }
                    while (itemTypeStart > first) BindCell(--itemTypeStart, true);
                    while (itemTypeEnd < end) BindCell(itemTypeEnd++, false);
                }
            }
            else
            {
                while (itemTypeStart < first && m_Content.childCount > 0)
                {
                    prefabSource.ReturnObject(m_Content.GetChild(0));
                    itemTypeStart++;
                }
                while (itemTypeEnd > end && m_Content.childCount > 0)
                {
                    prefabSource.ReturnObject(m_Content.GetChild(m_Content.childCount - 1));
                    itemTypeEnd--;
                }
                existingStart = itemTypeStart;
                existingEnd = itemTypeEnd;
                if (m_Content.childCount == 0)
                {
                    itemTypeStart = itemTypeEnd = first;
                    existingStart = existingEnd = first;
                }
                while (itemTypeStart > first) BindCell(--itemTypeStart, true);
                while (itemTypeEnd < end) BindCell(itemTypeEnd++, false);
            }
            if (refreshExisting && dataSource != null && existingEnd > existingStart)
            {
                int childCount = m_Content.childCount;
                for (int i = 0; i < childCount; i++)
                {
                    int dataIdx = itemTypeStart + i;
                    if (dataIdx >= existingStart && dataIdx < existingEnd && dataIdx < totalCount)
                        ProvideCellData(m_Content.GetChild(i), dataIdx);
                }
            }
            if (!cards || !cards.Waterfall)
            {
                layout.padding.top = topPadding + Mathf.RoundToInt(firstRow * rowStride);
                layout.padding.bottom = bottomPadding + Mathf.RoundToInt((rows - endRow) * rowStride);
            }
            if ((force && !deferLayout) || !avoidSynchronousCanvasRebuild)
                LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
            else
                LayoutRebuilder.MarkLayoutForRebuild(m_Content);
#if ABPLAYER_PICO
            if (cards && CatalogHomeView.Instance is { } catalog && catalog.Grid == this && catalog.Network)
            {
                bool browse = !waterfall && catalog.Source == "bilibili" && end > first &&
                    catalog.Presentation && catalog.Presentation.State == CatalogPlaybackTransition.Phase.Library;
                catalog.Network.Covers.PrefetchRow(browse ? catalog.State.Items : null, prefetchStart, columns);
            }
#endif
            float elapsedMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - sw0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            if (LastFrameUpdateWindowId != Time.frameCount) { LastFrameUpdateWindowId = Time.frameCount; LastFrameUpdateWindowMs = 0f; }
            LastFrameUpdateWindowMs += elapsedMs;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            trace?.Window(start);
#endif
        }

        public override void ClearCells()
        {
#if ABPLAYER_PICO
            if (CatalogHomeView.Instance is { } home && home.Grid == this && home.Network)
                home.Network.Covers.CancelPrefetch();
#endif
            if (windowed && layout)
            {
                layout.padding.top = topPadding;
                layout.padding.bottom = bottomPadding;
            }
            windowed = false;
            base.ClearCells();
        }

        public override void RefreshItemCount() => RefreshItemCount(refreshExisting: true);

        public void RefreshItemCount(bool refreshExisting)
        {
            if (!windowed) { base.RefreshItemCount(); return; }
            if (layout && ReadWindowMetrics(layout, out int cols, out float stride))
            {
                columns = cols;
                rowStride = stride;
            }
            // Appending below the visible rows only changes virtual padding. Let
            // UGUI combine the layout with the other changes before rendering.
            bool deferLayout = false;
#if ABPLAYER_PICO
            deferLayout = !refreshExisting && layout is CatalogGridLayout cards && !cards.Waterfall &&
                CatalogHomeView.Instance?.Grid == this && itemTypeEnd > itemTypeStart;
#endif
            UpdateWindow(true, refreshExisting: refreshExisting, deferLayout: deferLayout);
            if (!m_Dragging) ClampAndSetContentAnchoredPosition(m_Content.anchoredPosition);
        }

        protected override void LateUpdate()
        {
            base.LateUpdate();
            if (windowed && m_Content && isActiveAndEnabled) UpdateWindow(false);
        }

        protected override void Awake()
        {
            base.Awake();
            m_Horizontal = false;
            m_Vertical = true;
        }
    }
}
