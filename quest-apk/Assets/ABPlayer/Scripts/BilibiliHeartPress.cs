using UnityEngine;
using UnityEngine.EventSystems;

namespace ABPlayer
{
    // Only a completed Button click on the same target can submit a hold.
    internal sealed class BilibiliHeartPress : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IPointerExitHandler
    {
        int? pointer;
        float started;
        bool cancelled, released;
        internal bool Holding => pointer.HasValue && !cancelled && !released;
        internal bool Held => pointer.HasValue && Time.unscaledTime - started >= .8f;
        internal enum Choice { Cancel, Favorite, Triple }

        public void OnPointerDown(PointerEventData e)
        {
            if (e.button != PointerEventData.InputButton.Left) return;
            if (Holding && e.pointerId != pointer) { Cancel(); return; }
            pointer = e.pointerId;
            started = Time.unscaledTime;
            cancelled = released = false;
        }

        public void OnPointerUp(PointerEventData e)
        {
            if (e.pointerId == pointer) released = true;
        }

        public void OnPointerExit(PointerEventData e)
        {
            if (e.pointerId == pointer) Cancel();
        }

        internal Choice Click()
        {
            bool hold = released && Held;
            pointer = null;
            if (cancelled) return Choice.Cancel;
            return hold ? Choice.Triple : Choice.Favorite;
        }

        internal void Cancel()
        {
            if (pointer.HasValue) cancelled = true;
            pointer = null;
        }

        void OnDisable() => Cancel();
        void OnApplicationFocus(bool active) { if (!active) Cancel(); }
    }
}
