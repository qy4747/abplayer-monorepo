using System;
using UnityEngine;
using UnityEngine.EventSystems;

namespace ABPlayer
{
    /// <summary>
    /// Standard UGUI pointer surface used by LoungeComicReader's high-resolution OVROverlay canvas.
    /// </summary>
    internal sealed class LoungeComicPointerSurface : MonoBehaviour,
        IPointerClickHandler, IBeginDragHandler, IDragHandler, IEndDragHandler
    {
        internal Action<Vector2> OnClickLocal;
        internal Action<Vector2> OnDragDelta;
        internal Action<Vector2> OnSwipeEnd;
        internal float DragBeyondTapThresholdPx = LoungeRules.ComicTapDragBasePx;
        Vector2 startLocal;
        Vector2 lastLocal;
        bool dragging;
        bool draggedBeyondTap;
        float suppressClickUntil;
        RectTransform rect;

        void Awake() => rect = (RectTransform)transform;

        bool ToLocal(PointerEventData e, out Vector2 local) =>
            RectTransformUtility.ScreenPointToLocalPointInRectangle(rect, e.position, e.pressEventCamera ?? e.enterEventCamera, out local);

        public void OnBeginDrag(PointerEventData e)
        {
            dragging = true;
            draggedBeyondTap = false;
            if (ToLocal(e, out var p)) startLocal = lastLocal = p;
        }

        public void OnDrag(PointerEventData e)
        {
            if (!dragging || !ToLocal(e, out var p)) return;
            float tapPx = Mathf.Max(1f, DragBeyondTapThresholdPx);
            if (!draggedBeyondTap && (p - startLocal).sqrMagnitude > tapPx * tapPx)
                draggedBeyondTap = true;
            Vector2 delta = p - lastLocal;
            lastLocal = p;
            OnDragDelta?.Invoke(delta);
        }

        public void OnEndDrag(PointerEventData e)
        {
            if (!dragging) return;
            dragging = false;
            if (draggedBeyondTap) suppressClickUntil = Time.unscaledTime + 0.12f;
            if (ToLocal(e, out var p)) OnSwipeEnd?.Invoke(p - startLocal);
            else OnSwipeEnd?.Invoke(lastLocal - startLocal);
        }

        public void OnPointerClick(PointerEventData e)
        {
            if (dragging || Time.unscaledTime < suppressClickUntil) return;
            if (ToLocal(e, out var p)) OnClickLocal?.Invoke(p);
        }
    }
}
