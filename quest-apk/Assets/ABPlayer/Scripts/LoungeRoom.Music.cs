using System;
using UnityEngine;
using UnityEngine.EventSystems;

namespace ABPlayer
{
    /// <summary>
    /// Standard UGUI drag/click seek bar surface used by LoungeMusicDrawer.
    /// </summary>
    internal sealed class LoungeSeekSurface : MonoBehaviour, IPointerDownHandler, IDragHandler
    {
        internal Action<float> OnRatio;
        RectTransform rect;

        void Awake() => rect = (RectTransform)transform;
        public void OnPointerDown(PointerEventData e) => Report(e);
        public void OnDrag(PointerEventData e) => Report(e);

        void Report(PointerEventData e)
        {
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rect, e.position, e.pressEventCamera ?? e.enterEventCamera, out var p))
                return;
            float w = Mathf.Max(1f, rect.rect.width);
            float ratio = Mathf.Clamp01((p.x - rect.rect.xMin) / w);
            OnRatio?.Invoke(ratio);
        }
    }
}
