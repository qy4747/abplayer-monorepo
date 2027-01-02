using System;
using System.Globalization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Unobtrusive floating HUD for Phase 1 playback controls:
    /// 1) Temporary hold-speed badge (e.g. "2.0x 临时倍速")
    /// 2) Thumbstick pre-select seek preview pill (target time, delta, progress bar,
    ///    and optional S2 chapter title + thumbnail slot)
    /// 3) Viewing hand-lock active indicator &amp; deliberate click/hold unlock pill.
    /// Allocates zero Quest OVROverlay slots while idle (host disabled when nothing shown).
    /// </summary>
    public sealed class PlaybackControlsHud : MonoBehaviour
    {
        internal const int HudCaptureLayer = 11;

        static readonly Vector2 SpeedBadgeSize = new Vector2(252f, 56f);
        static readonly Vector2 SeekPillCompactSize = new Vector2(468f, 108f);
        static readonly Vector2 SeekPillRichSize = new Vector2(548f, 152f);
        static readonly Vector2 HandLockPillSize = new Vector2(340f, 62f);

        enum ActiveMode
        {
            None = 0,
            HoldSpeed = 1,
            SeekPreview = 2,
            HandLock = 3
        }

        PlaybackControlsController controller;
        FloatingOverlayHost host;
        RectTransform front;

        // Hold-speed badge widgets
        RectTransform speedGroup;
        Image speedPlate;
        Image speedRim;
        TMP_Text speedText;

        // Seek preview pill widgets
        RectTransform seekGroup;
        Image seekPlate;
        Image seekRim;
        RectTransform thumbFrame;
        RawImage thumbImage;
        TMP_Text chapterTitleText;
        TMP_Text seekTimeText;
        TMP_Text seekDeltaText;
        TMP_Text seekHintText;
        RectTransform seekBarTrack;
        RectTransform seekBarFill;
        RectTransform seekBarOrigin;

        // Hand-lock unlock pill widgets
        RectTransform lockGroup;
        Image lockPlate;
        Image lockRim;
        Button unlockButton;
        TMP_Text lockLabelText;
        RectTransform lockBarTrack;
        RectTransform lockBarFill;

        ActiveMode mode = ActiveMode.None;
        bool initialized;
        bool holdSpeedShown;
        float activeBoostSpeed = 2.0f;
        bool seekPreviewShown;
        bool handLockShown;
        float handLockProgress01;
        float handLockBrightUntil;
        float currentLockAlpha = 0.42f;

        public bool IsVisible => host != null && host.IsOpen;
        public bool IsHandLockPillHovered => mode == ActiveMode.HandLock && host != null && host.IsHovered;

        internal void Initialize(PlaybackControlsController owner)
        {
            controller = owner;
        }

        void EnsureBuilt()
        {
            if (initialized) return;
            var style = CatalogHomeView.Instance ? CatalogHomeView.Instance.Style : CatalogAppearance.Active;
            if (!style) return;
            initialized = true;

            var topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            Transform sharedUiParent = FloatingOverlayHost.ResolveSharedUiParent(CatalogHomeView.Instance, topBar);

            host = new FloatingOverlayHost(
                "PlaybackControlsHudRoot",
                "PlaybackControlsHudFront",
                SeekPillRichSize,
                SeekPillRichSize,
                sortingOrderOffset: 32,
                captureLayer: HudCaptureLayer,
                style: style,
                sharedUiParent: sharedUiParent,
                owner: topBar,
                compositionDepth: -4,
                maxTextureSize: 1024,
                withFrostedBackground: false);
            front = host.Front;

            BuildSpeedBadge(style);
            BuildSeekPreviewPill(style);
            BuildHandLockPill(style);
            ApplyMode();
        }

        void BuildSpeedBadge(CatalogAppearance style)
        {
            speedGroup = Rect(front, "HoldSpeedBadge");
            Stretch(speedGroup);
            speedRim = RoundedSurface(speedGroup, new Color(0.45f, 0.90f, 1.0f, 0.78f), 28f, hit: false);

            var inner = Rect(speedGroup, "Plate");
            inner.anchorMin = Vector2.zero;
            inner.anchorMax = Vector2.one;
            inner.offsetMin = new Vector2(2f, 2f);
            inner.offsetMax = new Vector2(-2f, -2f);
            speedPlate = RoundedSurface(inner, new Color(0.08f, 0.11f, 0.16f, 0.90f), 26f, hit: false);

            speedText = Text(speedGroup, "SpeedLabel", "2.0× 临时倍速", 21f, Color.white, center: true);
            speedText.fontStyle = FontStyles.Bold;
            Stretch(speedText.rectTransform);
            speedGroup.gameObject.SetActive(false);
        }

        void BuildSeekPreviewPill(CatalogAppearance style)
        {
            seekGroup = Rect(front, "SeekPreviewPill");
            Stretch(seekGroup);
            seekRim = RoundedSurface(seekGroup, new Color(1f, 1f, 1f, 0.34f), 22f, hit: false);

            var inner = Rect(seekGroup, "Plate");
            inner.anchorMin = Vector2.zero;
            inner.anchorMax = Vector2.one;
            inner.offsetMin = new Vector2(2f, 2f);
            inner.offsetMax = new Vector2(-2f, -2f);
            seekPlate = RoundedSurface(inner, new Color(0.08f, 0.10f, 0.14f, 0.92f), 20f, hit: false);

            // Optional S2 chapter/trickplay thumbnail slot (left side; hidden when no Texture supplied)
            thumbFrame = Rect(seekGroup, "ThumbFrame");
            Box(thumbFrame, 16f, 18f, 160f, 90f);
            RoundedSurface(thumbFrame, new Color(0f, 0f, 0f, 0.55f), 10f, hit: false);
            var thumbRect = Rect(thumbFrame, "ThumbRaw");
            thumbRect.anchorMin = Vector2.zero;
            thumbRect.anchorMax = Vector2.one;
            thumbRect.offsetMin = new Vector2(2f, 2f);
            thumbRect.offsetMax = new Vector2(-2f, -2f);
            thumbImage = thumbRect.gameObject.AddComponent<RawImage>();
            thumbImage.raycastTarget = false;
            thumbFrame.gameObject.SetActive(false);

            chapterTitleText = Text(seekGroup, "ChapterTitle", "", 16f, new Color(0.76f, 0.92f, 1f, 0.96f), center: false);
            chapterTitleText.fontStyle = FontStyles.Bold;
            Box(chapterTitleText.rectTransform, 20f, 14f, 428f, 24f);
            chapterTitleText.gameObject.SetActive(false);

            seekTimeText = Text(seekGroup, "TargetTime", "00:00", 26f, Color.white, center: false);
            seekTimeText.fontStyle = FontStyles.Bold;
            Box(seekTimeText.rectTransform, 20f, 16f, 240f, 34f);

            seekDeltaText = Text(seekGroup, "DeltaTime", "+10秒", 20f, new Color(0.45f, 0.94f, 1f, 1f), center: false);
            seekDeltaText.fontStyle = FontStyles.Bold;
            seekDeltaText.alignment = TextAlignmentOptions.MidlineRight;
            Box(seekDeltaText.rectTransform, 260f, 18f, 188f, 30f);

            seekBarTrack = Rect(seekGroup, "ProgressTrack");
            Box(seekBarTrack, 20f, 58f, 428f, 8f);
            RoundedSurface(seekBarTrack, new Color(1f, 1f, 1f, 0.22f), 4f, hit: false);

            seekBarFill = Rect(seekBarTrack, "Fill");
            seekBarFill.anchorMin = Vector2.zero;
            seekBarFill.anchorMax = new Vector2(0f, 1f);
            seekBarFill.offsetMin = Vector2.zero;
            seekBarFill.offsetMax = Vector2.zero;
            RoundedSurface(seekBarFill, new Color(0.36f, 0.92f, 1f, 0.98f), 4f, hit: false);

            seekBarOrigin = Rect(seekBarTrack, "OriginTick");
            seekBarOrigin.anchorMin = new Vector2(0f, 0.5f);
            seekBarOrigin.anchorMax = new Vector2(0f, 0.5f);
            seekBarOrigin.pivot = new Vector2(0.5f, 0.5f);
            seekBarOrigin.anchoredPosition = Vector2.zero;
            seekBarOrigin.sizeDelta = new Vector2(4f, 14f);
            Surface(seekBarOrigin, new Color(1f, 1f, 1f, 0.95f), hit: false, sprite: null);

            seekHintText = Text(seekGroup, "Hint", "松开跳转 · B 或反推摇杆取消", 14.5f, new Color(1f, 1f, 1f, 0.74f), center: false);
            Box(seekHintText.rectTransform, 20f, 74f, 428f, 22f);

            seekGroup.gameObject.SetActive(false);
        }

        void BuildHandLockPill(CatalogAppearance style)
        {
            lockGroup = Rect(front, "HandLockPill");
            Stretch(lockGroup);
            lockRim = RoundedSurface(lockGroup, new Color(1f, 0.84f, 0.45f, 0.72f), 31f, hit: false);

            var inner = Rect(lockGroup, "Plate");
            inner.anchorMin = Vector2.zero;
            inner.anchorMax = Vector2.one;
            inner.offsetMin = new Vector2(2f, 2f);
            inner.offsetMax = new Vector2(-2f, -2f);
            lockPlate = RoundedSurface(inner, new Color(0.10f, 0.11f, 0.15f, 0.92f), 29f, hit: true);

            unlockButton = AttachButton(inner, lockPlate);
            unlockButton.name = "UnlockHandLock";
            unlockButton.onClick.AddListener(OnUnlockPillClicked);

            lockLabelText = Text(lockGroup, "LockLabel", "防误触锁已开 · 点击解锁", 17.5f, Color.white, center: true);
            lockLabelText.fontStyle = FontStyles.Bold;
            Box(lockLabelText.rectTransform, 14f, 10f, HandLockPillSize.x - 28f, 30f);

            lockBarTrack = Rect(lockGroup, "UnlockProgressTrack");
            Box(lockBarTrack, 32f, 44f, HandLockPillSize.x - 64f, 6f);
            RoundedSurface(lockBarTrack, new Color(1f, 1f, 1f, 0.22f), 3f, hit: false);

            lockBarFill = Rect(lockBarTrack, "Fill");
            lockBarFill.anchorMin = Vector2.zero;
            lockBarFill.anchorMax = new Vector2(0f, 1f);
            lockBarFill.offsetMin = Vector2.zero;
            lockBarFill.offsetMax = Vector2.zero;
            RoundedSurface(lockBarFill, new Color(1f, 0.84f, 0.45f, 0.98f), 3f, hit: false);
            lockBarTrack.gameObject.SetActive(false);

            lockGroup.gameObject.SetActive(false);
        }

        void OnUnlockPillClicked()
        {
            controller?.SetHandLocked(false);
        }

        public void ShowHoldSpeedBadge(float speed)
        {
            holdSpeedShown = true;
            activeBoostSpeed = speed;
            EnsureBuilt();
            if (!initialized) return;
            if (speedText)
                speedText.text = speed.ToString("0.0", CultureInfo.InvariantCulture) + "× 临时倍速";
            ApplyMode();
        }

        public void HideHoldSpeedBadge()
        {
            if (!holdSpeedShown) return;
            holdSpeedShown = false;
            ApplyMode();
        }

        public void ShowSeekPreview(ThumbstickPreSelectEvent ev, SeekPreviewRichInfo richInfo)
        {
            seekPreviewShown = true;
            EnsureBuilt();
            if (!initialized) return;

            bool hasThumb = richInfo.HasThumbnail;
            bool hasChapter = richInfo.HasChapterTitle;
            Vector2 targetSize = hasThumb ? SeekPillRichSize : (hasChapter ? new Vector2(468f, 128f) : SeekPillCompactSize);
            host.SetSize(targetSize);

            float contentX = hasThumb ? 190f : 20f;
            float contentW = targetSize.x - contentX - 20f;

            if (thumbFrame)
            {
                thumbFrame.gameObject.SetActive(hasThumb);
                if (hasThumb && thumbImage)
                {
                    thumbImage.texture = richInfo.Thumbnail;
                    thumbImage.uvRect = richInfo.ThumbnailUv;
                    Box(thumbFrame, 16f, (targetSize.y - 90f) * 0.5f, 160f, 90f);
                }
            }

            float cursorY = 14f;
            if (chapterTitleText)
            {
                chapterTitleText.gameObject.SetActive(hasChapter);
                if (hasChapter)
                {
                    chapterTitleText.text = richInfo.ChapterTitle;
                    Box(chapterTitleText.rectTransform, contentX, cursorY, contentW, 24f);
                    cursorY += 26f;
                }
            }

            string targetStr = TimestampBookmarkRules.FormatTimestampMs(ev.TargetMs);
            string durStr = ev.DurationMs > 0L ? " / " + TimestampBookmarkRules.FormatTimestampMs(ev.DurationMs) : "";
            if (seekTimeText)
            {
                seekTimeText.text = targetStr + durStr;
                Box(seekTimeText.rectTransform, contentX, cursorY, contentW * 0.66f, 34f);
            }

            if (seekDeltaText)
            {
                seekDeltaText.text = FormatSignedDelta(ev.DeltaMs);
                Box(seekDeltaText.rectTransform, contentX + contentW * 0.64f, cursorY + 2f, contentW * 0.36f, 30f);
            }

            cursorY += 42f;
            if (seekBarTrack)
            {
                Box(seekBarTrack, contentX, cursorY, contentW, 8f);
                float targetNorm = ev.DurationMs > 0L ? Mathf.Clamp01((float)((double)ev.TargetMs / ev.DurationMs)) : 0f;
                float originNorm = ev.DurationMs > 0L ? Mathf.Clamp01((float)((double)ev.BaseMs / ev.DurationMs)) : 0f;
                if (seekBarFill) seekBarFill.anchorMax = new Vector2(targetNorm, 1f);
                if (seekBarOrigin)
                {
                    seekBarOrigin.anchorMin = new Vector2(originNorm, 0.5f);
                    seekBarOrigin.anchorMax = new Vector2(originNorm, 0.5f);
                    seekBarOrigin.anchoredPosition = Vector2.zero;
                }
            }

            cursorY += 16f;
            if (seekHintText)
            {
                seekHintText.text = ev.HitSeekCap
                    ? "已达当前可拖动上限 · 松开跳转"
                    : "松开跳转 · B/Y 或反推摇杆取消";
                Box(seekHintText.rectTransform, contentX, cursorY, contentW, 22f);
            }

            ApplyMode();
        }

        public void HideSeekPreview()
        {
            if (thumbImage) thumbImage.texture = null;
            if (!seekPreviewShown) return;
            seekPreviewShown = false;
            ApplyMode();
        }

        public void SetHandLockState(bool locked, float unlockProgress01, bool pulseHint)
        {
            handLockShown = locked;
            handLockProgress01 = Mathf.Clamp01(unlockProgress01);
            if (pulseHint)
                handLockBrightUntil = Time.unscaledTime + 2.6f;

            if (locked)
            {
                EnsureBuilt();
                if (!initialized) return;
                UpdateHandLockVisuals();
            }
            ApplyMode();
        }

        public void PulseHandLockHint()
        {
            if (!handLockShown) return;
            handLockBrightUntil = Time.unscaledTime + 2.6f;
            UpdateHandLockVisuals();
        }

        public void HideAll()
        {
            if (thumbImage) thumbImage.texture = null;
            holdSpeedShown = false;
            seekPreviewShown = false;
            handLockShown = false;
            handLockProgress01 = 0f;
            ApplyMode();
        }

        void UpdateHandLockVisuals()
        {
            if (!initialized) return;
            bool holdingUnlock = handLockProgress01 > 0.01f;
            if (lockLabelText)
            {
                lockLabelText.text = holdingUnlock
                    ? "松手取消 · 继续长按解锁…"
                    : "防误触锁已开 · 点击或长按 B/Y 解锁";
            }
            if (lockBarTrack)
            {
                lockBarTrack.gameObject.SetActive(holdingUnlock);
                if (holdingUnlock && lockBarFill)
                    lockBarFill.anchorMax = new Vector2(handLockProgress01, 1f);
            }
        }

        void ApplyMode()
        {
            if (!initialized || host == null)
            {
                mode = ActiveMode.None;
                return;
            }

            ActiveMode next = ActiveMode.None;
            if (handLockShown) next = ActiveMode.HandLock;
            else if (seekPreviewShown) next = ActiveMode.SeekPreview;
            else if (holdSpeedShown) next = ActiveMode.HoldSpeed;

            mode = next;
            if (speedGroup) speedGroup.gameObject.SetActive(mode == ActiveMode.HoldSpeed);
            if (seekGroup) seekGroup.gameObject.SetActive(mode == ActiveMode.SeekPreview);
            if (lockGroup) lockGroup.gameObject.SetActive(mode == ActiveMode.HandLock);
            if (mode != ActiveMode.SeekPreview && thumbImage && thumbImage.texture != null)
                thumbImage.texture = null;

            if (mode == ActiveMode.None)
            {
                if (host.HitCollider) host.HitCollider.enabled = false;
                if (host.RayInteractable) host.RayInteractable.enabled = false;
                host.HideDirect();
                return;
            }

            if (mode == ActiveMode.HoldSpeed)
                host.SetSize(SpeedBadgeSize);
            else if (mode == ActiveMode.HandLock)
                host.SetSize(HandLockPillSize);

            bool interactive = mode == ActiveMode.HandLock;
            if (host.HitCollider) host.HitCollider.enabled = interactive;
            if (host.RayInteractable) host.RayInteractable.enabled = interactive;
            if (host.FrontAlpha)
            {
                host.FrontAlpha.interactable = interactive;
                host.FrontAlpha.blocksRaycasts = interactive;
            }

            UpdatePose();
            host.ShowDirect();
        }

        void LateUpdate()
        {
            if (mode == ActiveMode.None || host == null || !host.IsOpen) return;

            UpdatePose();

            if (mode == ActiveMode.HandLock && host.FrontAlpha)
            {
                bool bright = host.IsHovered || handLockProgress01 > 0.01f || Time.unscaledTime < handLockBrightUntil;
                float targetAlpha = bright ? 0.98f : 0.42f;
                float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
                currentLockAlpha = Mathf.MoveTowards(currentLockAlpha, targetAlpha, dt * 3.2f);
                host.FrontAlpha.alpha = currentLockAlpha;
            }
            else if (host.FrontAlpha)
            {
                host.FrontAlpha.alpha = 1f;
            }
        }

        void UpdatePose()
        {
            if (host == null) return;
            var player = MyVulkanSurfacePlugin.Instance;
            bool inPano = player && player.IsPanoMode.Value;
            Transform eye = ScreenCurvature.ResolveEyeTransform();

            if (inPano || !Relighted.GetScreenTransform() || !Relighted.GetScreenTransform().gameObject.activeInHierarchy)
            {
                if (!eye) return;
                float dist = 1.55f;
                float yOffset = mode == ActiveMode.HoldSpeed ? 0.24f
                    : mode == ActiveMode.HandLock ? -0.34f : -0.14f;
                Vector3 fwd = eye.forward;
                Vector3 up = eye.up;
                Vector3 pos = eye.position + fwd * dist + up * yOffset;
                Quaternion rot = PlaceOnStart.FacingRotation(eye, pos);
                host.SetPose(pos, rot, 1f);
                return;
            }

            Transform screen = Relighted.GetScreenTransform();
            float screenH = Mathf.Abs(screen.lossyScale.y);
            var uiParent = ABPlayer.Interaction.CommonData.GetUIParent();
            float baseScale = uiParent ? Mathf.Clamp(uiParent.lossyScale.x, 0.65f, 1.45f) : 1f;

            float vertOffset;
            float fwdOffset;
            if (mode == ActiveMode.HoldSpeed)
            {
                vertOffset = screenH * 0.36f;
                fwdOffset = 0.08f * baseScale;
            }
            else if (mode == ActiveMode.HandLock)
            {
                vertOffset = -(screenH * 0.5f + 0.095f * baseScale);
                fwdOffset = 0.06f * baseScale;
            }
            else
            {
                vertOffset = -screenH * 0.18f;
                fwdOffset = 0.09f * baseScale;
            }

            Vector3 worldPos = screen.position + screen.up * vertOffset - screen.forward * fwdOffset;
            Quaternion worldRot = screen.rotation;
            float finalScale = baseScale;

            if (eye)
            {
                Vector3 toTarget = worldPos - eye.position;
                float targetDist = toTarget.magnitude;
                if (ScreenCurvatureRules.ResolveFarPopupPlacement(targetDist, baseScale, out float clampedDist, out float clampedScale))
                {
                    Vector3 dir = targetDist > 1e-4f ? toTarget / targetDist : eye.forward;
                    worldPos = eye.position + dir * clampedDist;
                    worldRot = PlaceOnStart.FacingRotation(eye, worldPos);
                    finalScale = clampedScale;
                }
            }

            host.SetPose(worldPos, worldRot, finalScale);
        }

        static string FormatSignedDelta(long deltaMs)
        {
            long absSec = Math.Abs(deltaMs) / 1000L;
            long mins = absSec / 60L;
            long secs = absSec % 60L;
            string sign = deltaMs >= 0L ? "+" : "-";
            return mins > 0L
                ? sign + mins.ToString() + ":" + secs.ToString("D2")
                : sign + secs.ToString() + "秒";
        }

        void OnDestroy()
        {
            host?.Dispose();
            host = null;
        }
    }
}
