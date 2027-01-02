using UnityEngine.UI;
using System;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;

namespace ABPlayer
{
    public abstract class LoopScrollRectBase : UIBehaviour
    {
        public enum MovementType
        {
            Unrestricted = 0,
            Elastic = 1,
            Clamped = 2,
        }

        public enum ScrollbarVisibility
        {
            Permanent = 0,
            AutoHide = 1,
            AutoHideAndExpandViewport = 2,
        }

        [Serializable]
        public class ScrollRectEvent : UnityEvent<Vector2> { }

        public int totalCount;
        public bool reverseDirection;
        public RectTransform m_Content;
        public bool m_Horizontal = true;
        public bool m_Vertical = true;
        public MovementType m_MovementType = MovementType.Elastic;
        public float m_Elasticity = 0.1f;
        public bool m_Inertia = true;
        public float m_DecelerationRate = 0.135f;
        public float m_ScrollSensitivity = 1.0f;
        public RectTransform m_Viewport;
        public Scrollbar m_HorizontalScrollbar;
        public Scrollbar m_VerticalScrollbar;
        public ScrollbarVisibility m_HorizontalScrollbarVisibility;
        public ScrollbarVisibility m_VerticalScrollbarVisibility;
        public float m_HorizontalScrollbarSpacing;
        public float m_VerticalScrollbarSpacing;
        public ScrollRectEvent m_OnValueChanged = new ScrollRectEvent();

        public RectTransform content { get => m_Content; set => m_Content = value; }
        public RectTransform viewport { get => m_Viewport; set => m_Viewport = value; }

        [NonSerialized] public LoopScrollPrefabSource prefabSource;
        [NonSerialized] public LoopScrollDataSource dataSource;
        [NonSerialized] public Action onScrollPastEnd;

        protected int itemTypeStart;
        protected int itemTypeEnd;
        protected Vector2 m_Velocity;
        protected bool m_Dragging;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
        internal bool DebugDragging => m_Dragging;
#endif
        protected Vector2 m_PrevDragLocalPos;

        public Vector2 velocity
        {
            get => m_Velocity;
            set => m_Velocity = value;
        }

        public RectTransform viewRect
        {
            get
            {
                if (m_Viewport != null) return m_Viewport;
                return transform as RectTransform;
            }
        }

        public float verticalNormalizedPosition
        {
            get
            {
                if (m_Content == null || viewRect == null) return 1f;
                float contentHeight = m_Content.rect.height;
                float viewHeight = viewRect.rect.height;
                if (contentHeight <= viewHeight) return 1f;
                float maxScroll = contentHeight - viewHeight;
                return 1f - Mathf.Clamp01(m_Content.anchoredPosition.y / maxScroll);
            }
            set
            {
                if (m_Content == null || viewRect == null) return;
                float contentHeight = m_Content.rect.height;
                float viewHeight = viewRect.rect.height;
                float maxScroll = Mathf.Max(0f, contentHeight - viewHeight);
                Vector2 pos = m_Content.anchoredPosition;
                pos.y = (1f - Mathf.Clamp01(value)) * maxScroll;
                m_Content.anchoredPosition = pos;
                m_OnValueChanged?.Invoke(new Vector2(0f, Mathf.Clamp01(value)));
            }
        }

        public virtual void ClearCells()
        {
            if (m_Content == null) return;
            for (int i = m_Content.childCount - 1; i >= 0; i--)
            {
                Transform child = m_Content.GetChild(i);
                if (prefabSource != null)
                {
                    prefabSource.ReturnObject(child);
                }
                else
                {
                    if (Application.isPlaying)
                        UnityEngine.Object.Destroy(child.gameObject);
                    else
                        UnityEngine.Object.DestroyImmediate(child.gameObject);
                }
            }
            itemTypeStart = 0;
            itemTypeEnd = 0;
        }

        public virtual void RefreshCells()
        {
            if (!Application.isPlaying || m_Content == null || dataSource == null) return;
            int childCount = m_Content.childCount;
            for (int i = 0; i < childCount; i++)
            {
                int dataIdx = itemTypeStart + i;
                if (dataIdx >= 0 && (totalCount < 0 || dataIdx < totalCount))
                {
                    ProvideCellData(m_Content.GetChild(i), dataIdx);
                }
            }
        }

        public virtual void RefreshItemCount()
        {
            if (!m_Content || prefabSource == null) return;
            while (itemTypeEnd > totalCount && m_Content.childCount > 0)
            {
                prefabSource.ReturnObject(m_Content.GetChild(m_Content.childCount - 1));
                itemTypeEnd--;
            }
            while (itemTypeEnd < totalCount) BindCell(itemTypeEnd++, false);
            RefreshCells();
            LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
        }

        public virtual void RefillCells(int startItem = 0, bool fillViewRect = false, float contentOffset = 0f)
        {
            if (m_Content == null) return;

            ClearCells();

            if (totalCount == 0 || prefabSource == null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
                return;
            }

            int startIdx = Mathf.Max(0, startItem);
            int countToCreate = totalCount > 0 ? totalCount : 0;
            itemTypeStart = startIdx;
            itemTypeEnd = startIdx;

            for (int idx = startIdx; idx < countToCreate; idx++)
            {
                BindCell(idx, false);
                itemTypeEnd = idx + 1;
            }

            Vector2 anchored = m_Content.anchoredPosition;
            anchored.y = contentOffset;
            m_Content.anchoredPosition = anchored;
            m_Velocity = Vector2.zero;

            LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
            Canvas.ForceUpdateCanvases();
        }

        protected void BindCell(int index, bool first)
        {
            var go = prefabSource.GetObject(index);
            if (!go) return;
            var cell = go.transform;
            cell.SetParent(m_Content, false);
            if (first) cell.SetAsFirstSibling();
            cell.localScale = Vector3.one;
            cell.localRotation = Quaternion.identity;
            var position = cell.localPosition;
            cell.localPosition = new Vector3(position.x, position.y, 0);
            go.SetActive(true);
            go.name = $"DiscoveryCell_{index}";
            ProvideCellData(cell, index);
        }

        protected void ProvideCellData(Transform cell, int index)
        {
            if (dataSource == null) return;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            FieldDebug.PicoFieldTrace.Current?.Bind();
#endif
            dataSource.ProvideData(cell, index);
        }

        public int GetFirstItem(out float offset)
        {
            offset = m_Content != null ? m_Content.anchoredPosition.y : 0f;
            return itemTypeStart;
        }

        public int GetLastItem(out float offset)
        {
            offset = m_Content != null ? m_Content.anchoredPosition.y : 0f;
            return Mathf.Max(itemTypeStart, itemTypeEnd - 1);
        }

        public void ScrollByDelta(Vector2 delta)
        {
            if (m_Content == null) return;
            Vector2 pos = m_Content.anchoredPosition;
            if (m_Horizontal) pos.x += delta.x;
            if (m_Vertical) pos.y += delta.y;
            ClampAndSetContentAnchoredPosition(pos);
        }

        protected void ClampAndSetContentAnchoredPosition(Vector2 pos)
        {
            if (m_Content == null) return;
            RectTransform vp = viewRect;
            bool pastVerticalEnd = false;
            if (vp != null && m_MovementType != MovementType.Unrestricted)
            {
                float maxScrollY = Mathf.Max(0f, m_Content.rect.height - vp.rect.height);
                if (m_Vertical && pos.y > maxScrollY + 0.5f) pastVerticalEnd = true;
                float clampedY = Mathf.Clamp(pos.y, 0f, maxScrollY);
                if (!Mathf.Approximately(clampedY, pos.y)) m_Velocity.y = 0f;
                pos.y = clampedY;
                float maxScrollX = Mathf.Max(0f, m_Content.rect.width - vp.rect.width);
                float clampedX = Mathf.Clamp(pos.x, -maxScrollX, 0f);
                if (!Mathf.Approximately(clampedX, pos.x)) m_Velocity.x = 0f;
                pos.x = clampedX;
            }
            m_Content.anchoredPosition = pos;
            m_OnValueChanged?.Invoke(new Vector2(0f, verticalNormalizedPosition));
            if (pastVerticalEnd) onScrollPastEnd?.Invoke();
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            m_Dragging = false;
            m_Velocity = Vector2.zero;
        }

        protected virtual void LateUpdate()
        {
            if (!Application.isPlaying || m_Content == null) return;
            if (!m_Dragging && m_Inertia && m_Velocity.sqrMagnitude > 0f)
            {
                if (m_Velocity.sqrMagnitude < 100f)
                {
                    m_Velocity = Vector2.zero;
                }
                else
                {
                    float dt = Time.unscaledDeltaTime;
                    Vector2 pos = m_Content.anchoredPosition + m_Velocity * dt;
                    m_Velocity *= Mathf.Pow(m_DecelerationRate, dt);
                    if (m_Velocity.sqrMagnitude < 100f) m_Velocity = Vector2.zero;
                    ClampAndSetContentAnchoredPosition(pos);
                }
            }
        }
    }

    public interface LoopScrollPrefabSource
    {
        GameObject GetObject(int index);
        void ReturnObject(Transform trans);
    }

    public interface LoopScrollDataSource
    {
        void ProvideData(Transform transform, int idx);
    }

    public abstract class LoopScrollRect : LoopScrollRectBase,
        IInitializePotentialDragHandler, IBeginDragHandler, IDragHandler, IEndDragHandler, IScrollHandler
    {
        private bool m_FirstDragFrame;

        protected override void OnDisable()
        {
            m_FirstDragFrame = false;
#if ABPLAYER_PICO
            dragHand = null;
            paceCoversUntil = 0;
#endif
            base.OnDisable();
        }

#if ABPLAYER_PICO
        private PicoGazePinch dragHand;
        private PicoScrollMotion handMotion;
        private float paceCoversUntil;
        internal bool HandScrolling => dragHand && (m_Dragging || m_Velocity.y != 0f);
        internal bool PaceCovers => HandScrolling || Time.unscaledTime < paceCoversUntil;

        private static PicoGazePinch HandForPointer(int pointerId)
        {
            var rig = Interaction.CommonData.GetOVRCameraRig();
            if (!rig) return null;
            bool Matches(PicoGazePinch hand) => hand && hand.ray && hand.ray.Identifier == pointerId;
            return Matches(rig.leftPinch) ? rig.leftPinch : Matches(rig.rightPinch) ? rig.rightPinch : null;
        }

        protected override void LateUpdate()
        {
            if (!dragHand) { base.LateUpdate(); return; }
            // A cancelled pointer can disappear without an end-drag callback.
            if (m_Dragging && dragHand.Active) return;
            if (m_Dragging || !m_Inertia || !m_Content || m_Velocity.y == 0f)
            {
                m_Dragging = false;
                m_Velocity = Vector2.zero;
                dragHand = null;
                return;
            }
            float dy = handMotion.Coast(ref m_Velocity.y, Time.unscaledDeltaTime);
            ClampAndSetContentAnchoredPosition(m_Content.anchoredPosition + Vector2.up * dy);
        }
#endif

        public virtual void OnInitializePotentialDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            m_Velocity = Vector2.zero;
        }

        public virtual void OnBeginDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            if (!IsActive() || m_Content == null) return;
            Vector2 start = eventData.position;
#if ABPLAYER_PICO
            if (m_Dragging && dragHand && dragHand.ray.Identifier != eventData.pointerId) return;
            dragHand = m_Vertical && !m_Horizontal ? HandForPointer(eventData.pointerId) : null;
            if (dragHand)
            {
                // ISDK starts dragging at the threshold. Recover the travel without seeding a fling.
                start = eventData.pressPosition;
                handMotion.Begin(Time.unscaledTime, dragHand.GazeTracked && CatalogHomeView.Instance?.Grid == this);
            }
#endif
            m_Dragging = true;
            m_FirstDragFrame = true;
            m_Velocity = Vector2.zero;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(viewRect, start, eventData.pressEventCamera, out m_PrevDragLocalPos);
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            FieldDebug.PicoFieldTrace.Current?.DragEdge(this, eventData.pointerId, true, dragHand, 0f);
#endif
        }

        public virtual void OnDrag(PointerEventData eventData)
        {
            if (!m_Dragging || eventData.button != PointerEventData.InputButton.Left) return;
            if (!IsActive() || m_Content == null) return;
#if ABPLAYER_PICO
            if (dragHand && dragHand.ray.Identifier != eventData.pointerId) return;
#endif
            if (RectTransformUtility.ScreenPointToLocalPointInRectangle(viewRect, eventData.position, eventData.pressEventCamera, out Vector2 localCursor))
            {
                Vector2 delta = localCursor - m_PrevDragLocalPos;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                FieldDebug.PicoFieldTrace.Current?.Drag(eventData.pointerId, delta.y);
#endif
                if (delta.sqrMagnitude < 1e-6f) return;
                m_PrevDragLocalPos = localCursor;
                Vector2 newPos = m_Content.anchoredPosition;
                if (m_Horizontal) newPos.x += delta.x;
                if (m_Vertical) newPos.y += delta.y;
#if ABPLAYER_PICO
                if (dragHand)
                {
                    m_Velocity.y = handMotion.Sample(m_Velocity.y, delta.y, Time.unscaledTime);
                    ClampAndSetContentAnchoredPosition(newPos);
                    return;
                }
#endif
                float dt = Mathf.Max(0.001f, Time.unscaledDeltaTime);
                if (m_FirstDragFrame)
                {
                    m_FirstDragFrame = false;
                    // Guard initial velocity seed against coalesced threshold-crossing spikes while preserving flicks.
                    Vector2 instantVel = delta / dt;
                    const float maxSeedSpeed = 3600f;
                    if (instantVel.sqrMagnitude > maxSeedSpeed * maxSeedSpeed)
                        instantVel = instantVel.normalized * maxSeedSpeed;
                    m_Velocity = instantVel * 0.5f;
                }
                else
                {
                    m_Velocity = Vector2.Lerp(m_Velocity, delta / dt, 0.5f);
                }
                ClampAndSetContentAnchoredPosition(newPos);
            }
        }

        public virtual void OnEndDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            float beforeRelease = m_Velocity.y;
#endif
#if ABPLAYER_PICO
            if (dragHand)
            {
                if (!m_Dragging || dragHand.ray.Identifier != eventData.pointerId) return;
                bool released = dragHand.Active && !PicoControllerRay.IsCancelling(eventData.pointerId);
                // A page requested at the edge of the grid may arrive after release.
                paceCoversUntil = Time.unscaledTime + 1f;
                m_Velocity.y = released && m_Inertia
                    ? handMotion.Release(m_Velocity.y, viewRect.rect.height, Time.unscaledTime) : 0f;
            }
#if ABPLAYER_FIELD_DEBUG
            if (m_Dragging) FieldDebug.PicoFieldTrace.Current?.DragEdge(this, eventData.pointerId, false, dragHand, beforeRelease);
#endif
#endif
            m_Dragging = false;
            m_FirstDragFrame = false;
        }

        public virtual void OnScroll(PointerEventData data)
        {
            if (!IsActive() || m_Content == null) return;
            // On Quest/Android, ScrollViewJoystickController owns smooth linear thumbstick scrolling.
            if (Application.platform == RuntimePlatform.Android) return;
            Vector2 delta = data.scrollDelta;
            delta.y *= -1f;
            float scaledY = Mathf.Clamp(delta.y * m_ScrollSensitivity, -400f, 400f);
            ScrollByDelta(new Vector2(0f, scaledY));
        }
    }

#if ABPLAYER_PICO
    // Keep the drag itself 1:1. ISDK skips stationary samples, so use real sample intervals.
    public struct PicoScrollMotion
    {
        const float CoastTime = .16f;
        float lastMove, remaining;
        bool gazeGrid;

        internal void Begin(float now, bool gazeGrid)
        {
            this.gazeGrid = gazeGrid;
            lastMove = now;
            remaining = 0;
        }

        internal float Sample(float speed, float dy, float now)
        {
            float dt = now - lastMove;
            if (dt <= 0) return speed;
            lastMove = now;
            if (dt > .06f) return 0;
            // A small fingertip recoil while opening the pinch shouldn't erase the swipe.
            if (speed * dy < 0 && (!gazeGrid || Mathf.Abs(dy) >= .25f * Mathf.Abs(speed) * dt)) speed = 0;
            return Mathf.Lerp(speed, dy / dt, 1 - Mathf.Exp(-dt / .032f));
        }

        internal float Release(float velocity, float height, float now)
        {
            float age = now - lastMove;
            if (height <= 0 || (!gazeGrid && age > .055f)) return 0;
            float flick = Mathf.Clamp(Mathf.Abs(velocity) / height - .65f, 0, 4f);
            remaining = gazeGrid ? .60f : CoastTime;
            // Allow time for the pinch to open, then fade to zero for a deliberate stop.
            if (gazeGrid) flick *= 2f * Mathf.InverseLerp(.10f, .055f, age);
            return Mathf.Sign(velocity) * flick * height;
        }

        internal float Coast(ref float velocity, float dt)
        {
            // Integrate a quadratic falloff exactly, including a long last frame.
            if (remaining <= 0) { velocity = 0; return 0; }
            float next = Mathf.Max(0, remaining - dt);
            float factor = next / remaining;
            float delta = velocity * remaining * (1 - factor * factor * factor) / 3;
            velocity *= factor * factor;
            remaining = next;
            return delta;
        }

#if UNITY_EDITOR
        public static void Check()
        {
            foreach (int hz in new[] { 45, 60, 72, 90, 120 })
            {
                var motion = new PicoScrollMotion();
                float dt = 1f / hz, v = 0;
                motion.Begin(0, gazeGrid: false);
                if (motion.Sample(0, 62, 0) != 0)
                    throw new InvalidOperationException("PICO first drag movement seeded a fling.");
                for (int i = 1; i <= hz; i++) v = motion.Sample(v, -3000 * dt, i * dt);
                if (motion.Release(v, 1000, 1.08f) != 0 || motion.Release(450, 1000, 1) != 0 ||
                    motion.Release(0, 1000, 1) != 0)
                    throw new InvalidOperationException($"PICO stationary or slow hand coast at {hz} Hz.");
                float speed = motion.Release(v, 1000, 1);
                float distance = 0;
                for (int i = 0; i < Mathf.CeilToInt(CoastTime * hz); i++)
                    distance += motion.Coast(ref speed, dt);
                if (speed != 0 || Mathf.Abs(distance + 2350 * CoastTime / 3) > .1f)
                    throw new InvalidOperationException($"PICO flick travel at {hz} Hz: {distance}");
                speed = motion.Release(50000, 1000, 1);
                if (Mathf.Abs(motion.Coast(ref speed, .25f) - 4000 * CoastTime / 3) > .1f || speed != 0)
                    throw new InvalidOperationException("PICO flick limit failed.");

                motion.Begin(0, gazeGrid: true);
                v = motion.Sample(0, 62, 0);
                if (v != 0 || motion.Release(450, 1000, 0) != 0)
                    throw new InvalidOperationException("PICO gaze short or slow drag seeded a fling.");
                int frames = Mathf.RoundToInt(.1f * hz);
                for (int i = 1; i <= frames; i++) v = motion.Sample(v, 3000 * dt, i * dt);
                float end = frames * dt;
                speed = motion.Release(v, 1000, end + dt);
                distance = 0;
                for (int i = 0; i < hz; i++) distance += motion.Coast(ref speed, dt);
                if (speed != 0 || distance < 850 || distance > 950)
                    throw new InvalidOperationException($"PICO gaze flick travel at {hz} Hz: {distance}");
                if (motion.Release(v, 1000, end + .07f) <= 0 || motion.Release(v, 1000, end + .11f) != 0)
                    throw new InvalidOperationException("PICO gaze delayed release or hold failed.");
                v = motion.Sample(v, -2, end + dt);
                if (motion.Release(v, 1000, end + dt) <= 0 || motion.Sample(v, -3000 * dt, end + 2 * dt) >= 0)
                    throw new InvalidOperationException("PICO gaze recoil or direction change failed.");
                speed = motion.Release(-50000, 1000, end + 2 * dt);
                if (Mathf.Abs(motion.Coast(ref speed, 1f) + 1600) > .1f || speed != 0)
                    throw new InvalidOperationException("PICO gaze flick limit failed.");
            }
        }
#endif
    }
#endif

    public class LoopVerticalScrollRect : LoopScrollRect
    {
        protected override void Awake()
        {
            base.Awake();
            m_Horizontal = false;
            m_Vertical = true;
        }
    }
}
