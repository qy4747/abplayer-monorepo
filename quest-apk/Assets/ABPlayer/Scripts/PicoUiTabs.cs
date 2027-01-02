#if ABPLAYER_PICO
using System;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    // A page owns visibility. Individual controls keep their own permission and media gates.
    internal sealed class PicoUiTabs
    {
        readonly Button[] buttons;
        readonly RectTransform[] pages;
        public int Index { get; private set; }
        public RectTransform this[int i] => pages[i];
        public Action Changed;

        public PicoUiTabs(RectTransform parent, CatalogAppearance style, float x, float y,
            float width, float height, float fontSize, params string[] labels)
        {
            var strip = Rect(parent, "Sections");
            Box(strip, x, y, width, height);
            float gap = height * .22f;
            float itemWidth = (width + gap) / labels.Length - gap;
            pages = new RectTransform[labels.Length];
            buttons = new Button[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                int index = i;
                var button = PillButton(strip, labels[i], () => Select(index), style, i == 0, false, fontSize);
                Box((RectTransform)button.transform, i * (itemWidth + gap), 0, itemWidth, height);
                buttons[i] = button;
                var page = Rect(parent, labels[i] + "页");
                Stretch(page);
                page.gameObject.SetActive(i == 0);
                pages[i] = page;
            }
        }

        // Existing popup builders place consecutive controls in the same top-left space.
        public void TakeSection(int index, int start, float offsetY = 0)
        {
            var page = pages[index];
            var root = page.parent;
            while (root.childCount > start)
            {
                var item = (RectTransform)root.GetChild(start);
                item.SetParent(page, false);
                item.anchoredPosition += Vector2.down * offsetY;
            }
        }

        void Select(int next)
        {
            if (Index == next) return;
            Haptics.Tick();
            pages[Index].gameObject.SetActive(false);
            SetPillSelected(buttons[Index], false);
            Index = next;
            pages[next].gameObject.SetActive(true);
            SetPillSelected(buttons[next], true);
            Changed?.Invoke();
        }
    }
}
#endif
