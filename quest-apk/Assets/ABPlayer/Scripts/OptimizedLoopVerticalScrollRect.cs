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
            UpdateWindow(true);
        }

        bool ConfigureWindow()
        {
            if (!m_Content || !viewRect || totalCount < 0) return false;
            var group = m_Content.GetComponent<LayoutGroup>();
            if (group is GridLayoutGroup grid && grid.constraint == GridLayoutGroup.Constraint.FixedColumnCount &&
                grid.startAxis == GridLayoutGroup.Axis.Horizontal && grid.startCorner == GridLayoutGroup.Corner.UpperLeft)
            {
                columns = Mathf.Max(1, grid.constraintCount);
                rowStride = grid.cellSize.y + grid.spacing.y;
            }
            else if (group is VerticalLayoutGroup list && prefabSource is BaseLoopScrollDataSource source && source.TemplateHeight > 0)
            {
                columns = 1;
                rowStride = source.TemplateHeight + list.spacing;
            }
            else return false;
            layout = group;
            topPadding = group.padding.top;
            bottomPadding = group.padding.bottom;
            return rowStride > 0;
        }

        int RowCount => (totalCount + columns - 1) / columns;

        void UpdateWindow(bool force, bool refreshExisting = false)
        {
            float y = m_Content.anchoredPosition.y - topPadding;
            int rows = RowCount;
            int overscan = visibleRowsOnly ? 0 : 1;
            float gap = visibleRowsOnly && layout is GridLayoutGroup grid ? grid.spacing.y : 0f;
            int firstRow = Mathf.Clamp(Mathf.FloorToInt((y + gap - extraTopVirtualizationExtent) / rowStride) - overscan, 0, Mathf.Max(0, rows - 1));
            int endRow = Mathf.Clamp(Mathf.CeilToInt((y + viewRect.rect.height + extraBottomVirtualizationExtent) / rowStride) + overscan, firstRow, rows);
#if ABPLAYER_PICO
            if (!visibleRowsOnly && CatalogHomeView.Instance?.Grid == this)
            {
                // Allocate the catalog's peak window up front. A fractional scroll
                // exposes one more row. Recycle the departing row before binding
                // its replacement instead of growing the pool under the pointer.
                float extent = viewRect.rect.height + extraTopVirtualizationExtent + extraBottomVirtualizationExtent;
                int span = Mathf.Min(rows, Mathf.CeilToInt(extent / rowStride) + 1 + 2 * overscan);
                firstRow = Mathf.Min(firstRow, rows - span);
                endRow = firstRow + span;
            }
#endif
            int first = firstRow * columns;
            int end = Mathf.Min(totalCount, endRow * columns);
            var cards = layout as CatalogGridLayout;
            if (cards && cards.Waterfall)
            {
                cards.Window(y, viewRect.rect.height, out first, out end);
                cards.First = first;
            }
            if (!force && !refreshExisting && first == itemTypeStart && end == itemTypeEnd) return;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            var trace = FieldDebug.PicoFieldTrace.Current;
            double start = trace != null ? Time.realtimeSinceStartupAsDouble : 0;
#endif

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
            int existingStart = itemTypeStart;
            int existingEnd = itemTypeEnd;
            if (m_Content.childCount == 0)
            {
                itemTypeStart = itemTypeEnd = first;
                existingStart = existingEnd = first;
            }
            while (itemTypeStart > first) BindCell(--itemTypeStart, true);
            while (itemTypeEnd < end) BindCell(itemTypeEnd++, false);
            if (refreshExisting && dataSource != null && existingEnd > existingStart)
            {
                int childCount = m_Content.childCount;
                for (int i = 0; i < childCount; i++)
                {
                    int dataIdx = itemTypeStart + i;
                    if (dataIdx >= existingStart && dataIdx < existingEnd && dataIdx < totalCount)
                        dataSource.ProvideData(m_Content.GetChild(i), dataIdx);
                }
            }
            if (!cards || !cards.Waterfall)
            {
                layout.padding.top = topPadding + Mathf.RoundToInt(firstRow * rowStride);
                layout.padding.bottom = bottomPadding + Mathf.RoundToInt((rows - endRow) * rowStride);
            }
            LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            trace?.Window(start);
#endif
        }

        public override void ClearCells()
        {
            if (windowed && layout)
            {
                layout.padding.top = topPadding;
                layout.padding.bottom = bottomPadding;
            }
            windowed = false;
            base.ClearCells();
        }

        public override void RefreshItemCount()
        {
            if (!windowed) { base.RefreshItemCount(); return; }
            UpdateWindow(true, refreshExisting: true);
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
