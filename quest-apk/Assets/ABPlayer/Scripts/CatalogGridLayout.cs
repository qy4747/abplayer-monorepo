using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    // Keep the provider's playlist order. Packing into the shortest column gives monotonically
    // increasing top edges, so the scroll view can recycle a contiguous range of card indices.
    internal sealed class CatalogGridLayout : GridLayoutGroup
    {
        readonly List<Rect> slots = new();
        float[] bottoms;
        float tallest, extent;
        internal bool Waterfall { get; private set; }
        internal int First { get; set; }
        internal float TotalHeight => padding.vertical + extent;
        internal float Top(int index) => Waterfall && index < slots.Count ? slots[index].y :
            (index / constraintCount) * (cellSize.y + spacing.y);
        internal float CellHeight(int index) => Waterfall ? slots[index].height : cellSize.y;

        internal void Arrange(bool waterfall, List<CatalogMedia> items, float captionHeight, bool reset)
        {
            if (reset || !waterfall || !Waterfall || slots.Count > items.Count)
            {
                First = 0;
                slots.Clear();
                tallest = extent = 0;
                if (waterfall) bottoms = new float[constraintCount];
            }
            Waterfall = waterfall;
            if (!waterfall) return;
            for (int i = slots.Count; i < items.Count; i++)
            {
                int col = 0;
                for (int j = 1; j < bottoms.Length; j++)
                    if (bottoms[j] < bottoms[col]) col = j;
                float aspect = items[i].ExternalCoverAspect;
                // Only crop the thumbnail. The source aspect used for playback stays intact.
                float h = aspect > 0 ? Mathf.Min(cellSize.y, cellSize.x / aspect + captionHeight) : cellSize.y;
                slots.Add(new Rect(col * (cellSize.x + spacing.x), bottoms[col], cellSize.x, h));
                tallest = Mathf.Max(tallest, h);
                extent = Mathf.Max(extent, bottoms[col] + h);
                bottoms[col] += h + spacing.y;
            }
        }

        int LowerBound(float y)
        {
            int low = 0, high = slots.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (slots[mid].y < y) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        internal void Window(float y, float height, out int first, out int end)
        {
            // Include cards beginning above the viewport whose lower part is still visible.
            first = LowerBound(y - tallest - spacing.y);
            end = LowerBound(y + height + spacing.y);
        }

        internal int FirstVisible(float offset, int count)
        {
            float y = Mathf.Max(0, offset);
            if (!Waterfall)
                return Mathf.Min(count - 1, Mathf.FloorToInt(y / (cellSize.y + spacing.y)) * constraintCount);
            for (int i = LowerBound(y - tallest); i < slots.Count; i++)
                if (slots[i].yMax > y) return i;
            return count - 1;
        }

        public override void CalculateLayoutInputVertical()
        {
            if (!Waterfall) { base.CalculateLayoutInputVertical(); return; }
            SetLayoutInputForAxis(TotalHeight, TotalHeight, -1, 1);
        }

        public override void SetLayoutHorizontal()
        {
            if (!Waterfall) { base.SetLayoutHorizontal(); return; }
            Place(0);
        }

        public override void SetLayoutVertical()
        {
            if (!Waterfall) { base.SetLayoutVertical(); return; }
            Place(1);
        }

        void Place(int axis)
        {
            for (int i = 0; i < rectChildren.Count && First + i < slots.Count; i++)
            {
                Rect r = slots[First + i];
                if (axis == 0) SetChildAlongAxis(rectChildren[i], 0, padding.left + r.x, r.width);
                else SetChildAlongAxis(rectChildren[i], 1, padding.top + r.y, r.height);
            }
        }
    }
}
