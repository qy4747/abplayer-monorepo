using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Networking;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    public class VideoProgressController : UnityEngine.MonoBehaviour
    {
        public class VideoPauseState
        {
        }

        public UnityEngine.UI.Slider videoProgressSlider;
        public UnityEngine.RectTransform videoProgressSliderCanvas;
        public UnityEngine.CanvasGroup videoProgressSliderCanvasGroup;
        public UnityEngine.BoxCollider videoProgressSliderBoxCollider;
        public UnityEngine.Transform videoProgressSliderTransform;
        public Oculus.Interaction.InteractableUnityEventWrapper videoProgressSliderInteractable;
        public TMPro.TextMeshProUGUI playbackTime;
        public UnityEngine.CanvasGroup playbackTimeCanvasGroup;
        public UnityEngine.UI.Button playButton;
        public UnityEngine.Sprite play_fill;
        public UnityEngine.Sprite pause_fill;
        public UnityEngine.UI.Image playButtonImage;
        public float targetProgress;
        public long totalDurationOfCurrentVideo;
        public UnityEngine.UI.Image FillImage;
        public UnityEngine.UI.Image BackgroundImage;
        public BrightnessController brightnessController;
        public UnityEngine.GameObject handle;
        public bool hoveringOnVideoProgressSlider;

        [System.NonSerialized] public bool isDraggingSlider;
        private MyVulkanSurfacePlugin _vulkanPlugin;
        private IDisposable _playStatusSub;
        readonly Tween timeFade = new();
        float smoothVelocity;
        float lastCapFeedbackAt = -10f;
        TMP_Text elapsedClock, durationClock;
        RectTransform bottomPill, clockRow;
        Transform clockHome;
        RawImage scrubPreview;
        GameObject scrubPreviewCard;
        Canvas scrubPreviewCanvas;
        SharedOVROverlayCanvas scrubSharedOverlay;
        UnityWebRequest previewRequest;
        string dragTrack, loadedSheet, requestedSheet;
        (string Url, string Bvid, long Cid) previewSource;
        BilibiliClient.VideoShots shots;
        Coroutine shotLookup;
        float nextPreviewAt, previewRequestedAt, lastPointerMoveAt, lastStaleAbortAt = -10f;
        long previewMs = -1, loadedPreviewMs = -1, lastScrubMs = -1;
        bool wasSliderHidden, gestureSeekPreview;
        float smoothedProgress, nativeProgress;
        long nativePosMs;
        string gestureTrack;
        Image gestureOriginMark;
        bool hasSmoothedProgress;
        internal bool ShowingScrubPreview => scrubPreview && scrubPreview.enabled && scrubPreview.texture;
        internal bool IsGestureSeekPreviewActive => gestureSeekPreview;

        internal void BindToolbarClocks(TMP_Text elapsed, TMP_Text duration)
        {
            elapsedClock = elapsed;
            durationClock = duration;
            clockRow = (RectTransform)elapsed.transform.parent;
            clockHome = clockRow.parent;
            playbackTimeCanvasGroup.gameObject.SetActive(false);
            DisplayTime(_vulkanPlugin ? _vulkanPlugin.PositionMs : 0);
        }

        internal void PlaceInToolbar(RectTransform shell, float inset, float row, float endInset,
            Vector3? below, float statusHeight)
        {
            var host = videoProgressSliderTransform;
            bool bottom = below.HasValue && clockRow;
            var center = host.parent.InverseTransformPoint(bottom ? below.Value :
                shell.TransformPoint(new Vector3(shell.rect.center.x - endInset * .5f,shell.rect.yMax-row)));
            center.z = host.localPosition.z;
            host.localPosition = center;
            var slider = (RectTransform)videoProgressSlider.transform;
            var canvas = videoProgressSliderCanvas;
            var hit = videoProgressSliderBoxCollider;
            float barWidth = bottom ? BrightnessController.StandardTopBarWidth : shell.rect.width;
            var span = shell.TransformVector(Vector3.right * (barWidth-2*inset-endInset));
            float width = slider.InverseTransformVector(span).magnitude;
            slider.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,width);
            BackgroundImage.rectTransform.parent.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,width);
            videoProgressSlider.fillRect.parent.GetComponent<RectTransform>().SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,width);
            // Both positions use the existing shared seek canvas, slider and PointableCanvas.
            if (bottom && !bottomPill)
            {
                bottomPill = CatalogWidgets.Rect(canvas, "Bottom progress");
                bottomPill.SetAsFirstSibling();
                var plate = shell.GetComponent<Image>();
                CatalogWidgets.Surface(bottomPill, plate.color, false, plate.sprite);
            }
            if (bottomPill)
            {
                bottomPill.gameObject.SetActive(bottom);
                var parent = bottom ? bottomPill : clockHome;
                if (clockRow.parent != parent)
                {
                    clockRow.SetParent(parent, false);
                    CatalogWidgets.Stretch(clockRow);
                    if (bottom) clockRow.offsetMax = new Vector2(0, row - 25f);
                }
                bottomPill.localScale = shell.localScale;
                bottomPill.sizeDelta = new Vector2(barWidth, 50f + statusHeight);
                slider.localPosition = bottom ? canvas.InverseTransformVector(shell.TransformVector(
                    new Vector3(-endInset * .5f, statusHeight * .5f))) : Vector3.zero;
                var area = (RectTransform)BackgroundImage.rectTransform.parent;
                area.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, bottom ? 56f : 20f);
                slider.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, bottom ? 56f : 20f);
            }
            if (bottom) span = shell.TransformVector(Vector3.right * barWidth);
            canvas.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, canvas.InverseTransformVector(span).magnitude);
            if (bottomPill) canvas.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical,
                bottom ? bottomPill.rect.height * bottomPill.localScale.y : .02f);
            hit.size = new Vector3(hit.transform.InverseTransformVector(span).magnitude,
                bottomPill ? canvas.rect.height : hit.size.y, hit.size.z);
        }

        bool IsSliderVisuallyHidden()
        {
            if (isDraggingSlider || hoveringOnVideoProgressSlider || gestureSeekPreview) return false;
            if (videoProgressSliderCanvasGroup && videoProgressSliderCanvasGroup.alpha <= 0.001f) return true;
            var topBar = ResolveTopBar();
            return topBar && topBar.topbarCanvasGroup && topBar.topbarCanvasGroup.alpha <= 0.001f;
        }

        void Update()
        {
            if (isDraggingSlider)
            {
                if (!_vulkanPlugin || dragTrack != _vulkanPlugin.CurrentTrackId) CancelSliderInteraction();
                else if (previewSource != default) UpdateScrubPreview();
                if (videoProgressSlider)
                {
                    smoothedProgress = videoProgressSlider.value;
                    hasSmoothedProgress = true;
                }
                return;
            }
            if (gestureSeekPreview)
            {
                if (!_vulkanPlugin || gestureTrack != _vulkanPlugin.CurrentTrackId) EndGestureSeekPreview(false);
                else if (previewSource != default) UpdateScrubPreview();
                return;
            }
            if (videoProgressSlider)
            {
                bool hidden = IsSliderVisuallyHidden();
                if (hidden)
                {
                    // Skip 90Hz UGUI layout/mesh rebuilds while the bar is hidden; snap cleanly once visible.
                    wasSliderHidden = true;
                    smoothVelocity = 0f;
                    return;
                }
                if (wasSliderHidden)
                {
                    wasSliderHidden = false;
                    smoothVelocity = 0f;
                    smoothedProgress = targetProgress;
                    hasSmoothedProgress = true;
                    if (Mathf.Abs(videoProgressSlider.value - targetProgress) > 0.00001f)
                        videoProgressSlider.SetValueWithoutNotify(targetProgress);
                    return;
                }
                if (!hasSmoothedProgress)
                {
                    smoothedProgress = videoProgressSlider.value;
                    hasSmoothedProgress = true;
                }
                float diffToTarget = Mathf.Abs(smoothedProgress - targetProgress);
                if (diffToTarget > 0.00001f)
                {
                    if (diffToTarget <= 0.0005f)
                    {
                        smoothedProgress = targetProgress;
                        smoothVelocity = 0f;
                    }
                    else
                    {
                        smoothedProgress = Mathf.SmoothDamp(smoothedProgress, targetProgress, ref smoothVelocity, .2f);
                        if (Mathf.Abs(smoothedProgress - targetProgress) <= 0.0005f)
                        {
                            smoothedProgress = targetProgress;
                            smoothVelocity = 0f;
                        }
                    }
                }
                float shownDiff = Mathf.Abs(smoothedProgress - videoProgressSlider.value);
                bool hitFinal = Mathf.Abs(smoothedProgress - targetProgress) <= 0.00001f && shownDiff > 0.00001f;
                if (shownDiff >= 0.0006f || hitFinal)
                    videoProgressSlider.SetValueWithoutNotify(smoothedProgress);
            }
        }

        void UpdateScrubPreview()
        {
            if (!elapsedClock || !videoProgressSlider || totalDurationOfCurrentVideo <= 0) return;
            var manager = PlayerApp.GetVideoPlayerManager();
            if (!manager || manager.ScrubSource != previewSource)
            {
                ClearScrubPreview();
                return;
            }
            float value = videoProgressSlider.value;
            long ms = Math.Min((long)(value * totalDurationOfCurrentVideo), Math.Max(0, totalDurationOfCurrentVideo - 150));
            long staleToleranceMs = Math.Max(2000L, totalDurationOfCurrentVideo / 100L);
            float now = Time.unscaledTime;
            if (lastScrubMs < 0 || Math.Abs(ms - lastScrubMs) >= 100)
            {
                lastScrubMs = ms;
                lastPointerMoveAt = now;
            }
            bool bili = previewSource.Cid > 0;
            if (bili && shots == null) return;
            Rect uv = new Rect(0, 0, 1, 1);
            string sheet = bili ? shots.Locate(ms, out uv) : null;
            // Coalesce pointer samples. One JPEG request or one Bilibili sheet can be in flight.
            if (previewRequest is { isDone: true })
            {
                using var completed = previewRequest;
                previewRequest = null;
                bool matched = bili
                    ? requestedSheet == sheet
                    : previewMs >= 0 && Math.Abs(ms - previewMs) <= staleToleranceMs;
                if (completed.result == UnityWebRequest.Result.Success && matched)
                {
                    var texture = DownloadHandlerTexture.GetContent(completed);
                    if (!scrubPreview)
                    {
                        var shell = CatalogHomeView.Instance?.Presentation?.Shell;
                        var barCanvas = shell ? shell.parent as RectTransform : null;
                        var cardParent = barCanvas ? barCanvas : (RectTransform)elapsedClock.transform.parent;
                        scrubPreviewCard = new GameObject("Seek preview card", typeof(RectTransform));
                        scrubPreviewCard.layer = cardParent.gameObject.layer;
                        var cardRect = (RectTransform)scrubPreviewCard.transform;
                        cardRect.SetParent(cardParent, false);
                        if (barCanvas)
                        {
                            cardRect.localScale = shell.localScale;
                            cardRect.anchorMin = cardRect.anchorMax = new Vector2(.5f, 1f);
                            cardRect.pivot = new Vector2(.5f, 0f);
                            cardRect.sizeDelta = new Vector2(200f, 116f);
                            var border = scrubPreviewCard.AddComponent<Image>();
                            border.color = new Color(.06f, .08f, .11f, .92f);
                            border.raycastTarget = false;
                            scrubPreviewCanvas = scrubPreviewCard.AddComponent<Canvas>();
                            scrubSharedOverlay = barCanvas.GetComponentInParent<SharedOVROverlayCanvas>();
                            if (scrubSharedOverlay) scrubSharedOverlay.RegisterRuntimeCanvas(scrubPreviewCanvas);
                        }
                        else
                        {
                            cardRect.anchorMin = cardRect.anchorMax = cardRect.pivot = new Vector2(.5f, 1f);
                            cardRect.sizeDelta = new Vector2(192f, 108f);
                        }
                        var host = new GameObject("Seek preview", typeof(RectTransform), typeof(RawImage));
                        host.layer = cardParent.gameObject.layer;
                        scrubPreview = host.GetComponent<RawImage>();
                        scrubPreview.raycastTarget = false;
                        var rect = scrubPreview.rectTransform;
                        rect.SetParent(cardRect, false);
                        rect.anchorMin = Vector2.zero;
                        rect.anchorMax = Vector2.one;
                        float pad = barCanvas ? 4f : 0f;
                        rect.offsetMin = new Vector2(pad, pad);
                        rect.offsetMax = new Vector2(-pad, -pad);
                    }
                    if (scrubPreview.texture) Destroy(scrubPreview.texture);
                    scrubPreview.texture = texture;
                    loadedSheet = requestedSheet;
                    loadedPreviewMs = bili ? -1 : previewMs;
                    if (scrubPreviewCard) scrubPreviewCard.SetActive(true);
                    scrubPreview.enabled = true;
                }
                else if (completed.result == UnityWebRequest.Result.Success)
                {
                    // Stale response after the pointer moved far away: drop it and refetch immediately.
                    if (!bili)
                    {
                        previewMs = -1;
                        nextPreviewAt = 0;
                    }
                }
                else
                {
                    if (completed.responseCode != 429)
                    {
                        loadedPreviewMs = -1;
                        if (scrubPreview) scrubPreview.enabled = false;
                    }
                    nextPreviewAt = now + (completed.responseCode == 429 ? .2f : .5f);
                    previewMs = -1;
                }
            }
            // If an in-flight non-Bilibili FFmpeg extraction is far behind the current pointer,
            // abort it (rate-limited so we don't saturate the server's 2-slot preview limiter)
            // once the pointer pauses or the stale request has lingered.
            if (!bili && previewRequest != null && previewMs >= 0 && Math.Abs(ms - previewMs) > staleToleranceMs &&
                now - lastStaleAbortAt >= .4f && (now - lastPointerMoveAt >= .15f || now - previewRequestedAt >= .45f))
            {
                previewRequest.Abort();
                previewRequest.Dispose();
                previewRequest = null;
                previewMs = -1;
                nextPreviewAt = 0;
                lastStaleAbortAt = now;
            }
            if (scrubPreview)
            {
                bool showPreview = bili
                    ? loadedSheet == sheet && scrubPreview.texture
                    : scrubPreview.texture && loadedPreviewMs >= 0 && Math.Abs(ms - loadedPreviewMs) <= staleToleranceMs;
                scrubPreview.enabled = showPreview;
                if (scrubPreviewCard && scrubPreviewCard.activeSelf != showPreview)
                    scrubPreviewCard.SetActive(showPreview);
                if (scrubPreview.uvRect != uv) scrubPreview.uvRect = uv;
                if (showPreview)
                {
                    var cardRect = scrubPreviewCard ? (RectTransform)scrubPreviewCard.transform : scrubPreview.rectTransform;
                    var parent = (RectTransform)cardRect.parent;
                    var slider = (RectTransform)videoProgressSlider.transform;
                    var shell = CatalogHomeView.Instance?.Presentation?.Shell;
                    bool aboveBar = scrubPreviewCanvas != null && shell && parent == shell.parent;
                    if (aboveBar) cardRect.localScale = shell.localScale;
                    float x = parent.InverseTransformPoint(slider.TransformPoint(
                        new Vector3(Mathf.Lerp(slider.rect.xMin, slider.rect.xMax, value), 0))).x - parent.rect.center.x;
                    float scaleX = Mathf.Abs(cardRect.localScale.x);
                    float scaleY = Mathf.Abs(cardRect.localScale.y);
                    float halfCard = cardRect.rect.width * .5f * scaleX + 4f * scaleX;
                    float half = Mathf.Max(0f, parent.rect.width * .5f - halfCard);
                    float y = aboveBar ? 10f * scaleY : -2f;
                    if (aboveBar && bottomPill && bottomPill.gameObject.activeSelf)
                        y += parent.InverseTransformPoint(bottomPill.TransformPoint(Vector3.up * bottomPill.rect.yMax)).y - parent.rect.yMax;
                    cardRect.anchoredPosition = new Vector2(Mathf.Clamp(x, -half, half), y);
                }
            }
            if (previewRequest != null || now < nextPreviewAt) return;
            if (bili ? loadedSheet == sheet : previewMs >= 0 && Math.Abs(ms - previewMs) < 100) return;
            previewMs = ms;
            previewRequestedAt = now;
            nextPreviewAt = now + .125f;
            requestedSheet = sheet;
            if (bili)
                previewRequest = BilibiliClient.RequestVideoSheet(sheet);
            else
            {
                string url = previewSource.Url + "?ms=" + ms;
                previewRequest = UnityWebRequestTexture.GetTexture(url, nonReadable: true);
                var network = PlayerApp.GetNetworkManager();
                var token = network.Connections.TokenForRequest(network.avmOrigin, url);
                if (!string.IsNullOrEmpty(token)) previewRequest.SetRequestHeader("X-Access-Token", token);
            }
            previewRequest.redirectLimit = 0;
            previewRequest.timeout = 3;
            previewRequest.SendWebRequest();
        }

        void ClearScrubPreview()
        {
            if (shotLookup != null) StopCoroutine(shotLookup);
            shotLookup = null;
            shots = null;
            requestedSheet = loadedSheet = null;
            previewSource = default;
            nextPreviewAt = previewRequestedAt = lastPointerMoveAt = 0;
            lastStaleAbortAt = -10f;
            previewMs = loadedPreviewMs = lastScrubMs = -1;
            previewRequest?.Abort();
            previewRequest?.Dispose();
            previewRequest = null;
            if (!scrubPreview) return;
            scrubPreview.enabled = false;
            if (scrubPreview.texture) Destroy(scrubPreview.texture);
            scrubPreview.texture = null;
            if (scrubPreviewCard) scrubPreviewCard.SetActive(false);
        }

        void SetSeekFeedback(bool active)
        {
            // The slider stretches the fill inside its parent. Keep the 20-unit hit area fixed.
            float height = active ? 10f : 8f;
            if (BackgroundImage) BackgroundImage.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height);
            if (FillImage && FillImage.rectTransform.parent is RectTransform fillArea)
                fillArea.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height);
            if (handle && handle.activeSelf != active) handle.SetActive(active);
        }

        void SetHoverVisual(bool hovered, float duration)
        {
            static void Alpha(Image image, float a)
            {
                if (!image) return;
                var c = image.color;
                if (Mathf.Abs(c.a - a) <= 1e-4f) return;
                c.a = a;
                image.color = c;
            }
            Alpha(FillImage, hovered ? 1f : .9f);
            Alpha(BackgroundImage, hovered ? .72f : .55f);
            bool canSeek = _vulkanPlugin == null || _vulkanPlugin.CanSeek;
            SetSeekFeedback(canSeek && (hovered || isDraggingSlider || gestureSeekPreview));
            if (playbackTimeCanvasGroup && !elapsedClock)
            {
                float from = playbackTimeCanvasGroup.alpha;
                float target = hovered ? 1f : 0f;
                if (Mathf.Abs(from - target) <= 1e-4f)
                {
                    timeFade.Stop(this);
                    playbackTimeCanvasGroup.alpha = target;
                }
                else
                {
                    timeFade.Play(this, duration, t => playbackTimeCanvasGroup.alpha = Mathf.Lerp(from, target, t));
                }
            }
        }

        private void Awake()
        {
            SetHoverVisual(false, 0f);
            _vulkanPlugin = UnityEngine.Object.FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            if (videoProgressSliderInteractable != null)
            {
                videoProgressSliderInteractable.WhenHover.AddListener(OnSliderHover);
                videoProgressSliderInteractable.WhenUnhover.AddListener(OnSliderUnhover);
            }
        }

        private void Start()
        {
            if (playButton != null)
            {
                playButton.onClick.RemoveListener(OnPlayButtonClick);
                playButton.onClick.AddListener(OnPlayButtonClick);
            }
            if (videoProgressSlider != null)
            {
                videoProgressSlider.onValueChanged.RemoveListener(OnSliderValueChanged);
                videoProgressSlider.onValueChanged.AddListener(OnSliderValueChanged);
            }
            if (_vulkanPlugin == null)
            {
                _vulkanPlugin = UnityEngine.Object.FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            }
            if (_vulkanPlugin != null)
            {
                _playStatusSub = _vulkanPlugin.PlayIntent.Subscribe(UpdatePlayButtonIcon);
            }
        }

        private void OnDisable()
        {
            hoveringOnVideoProgressSlider = false;
            wasSliderHidden = false;
            hasSmoothedProgress = false;
            smoothVelocity = 0f;
            EndGestureSeekPreview(false);
            CancelSliderInteraction();
            SetHoverVisual(false, 0f);
        }

        private void OnDestroy()
        {
            ClearScrubPreview();
            if (scrubSharedOverlay && scrubPreviewCanvas) scrubSharedOverlay.UnregisterRuntimeCanvas(scrubPreviewCanvas);
            if (scrubPreviewCard) Destroy(scrubPreviewCard);
            else if (scrubPreview) Destroy(scrubPreview.gameObject);
            if (playButton) playButton.onClick.RemoveListener(OnPlayButtonClick);
            if (videoProgressSlider) videoProgressSlider.onValueChanged.RemoveListener(OnSliderValueChanged);
            if (videoProgressSliderInteractable)
            {
                videoProgressSliderInteractable.WhenHover.RemoveListener(OnSliderHover);
                videoProgressSliderInteractable.WhenUnhover.RemoveListener(OnSliderUnhover);
            }
            _playStatusSub?.Dispose();
        }

        public void OnPlayButtonClick()
        {
            var vpm = ABPlayer.PlayerApp.GetVideoPlayerManager();
            if (vpm != null)
            {
                vpm.TogglePlayPause();
            }
            else if (_vulkanPlugin != null)
            {
                _vulkanPlugin.TogglePlayPause();
            }
        }

        public void UpdatePlayButtonIcon(bool showPause)
        {
            if (playButtonImage != null)
            {
                Sprite sp = showPause ? pause_fill : play_fill;
                if (sp != null) playButtonImage.sprite = sp;
            }
        }

        TopBarPanelView cachedTopBar;
        TopBarPanelView ResolveTopBar() => cachedTopBar ? cachedTopBar : (cachedTopBar = UnityEngine.Object.FindFirstObjectByType<ABPlayer.TopBarPanelView>(FindObjectsInactive.Include));

        public void OnSliderHover()
        {
            hoveringOnVideoProgressSlider = true;
            SetHoverVisual(true, .15f);
            ResolveTopBar()?.RefreshHoverState();
        }

        public void OnSliderUnhover()
        {
            hoveringOnVideoProgressSlider = false;
            SetHoverVisual(false, .15f);
            ResolveTopBar()?.RefreshHoverState();
        }

        public void OnSliderBeginInteract()
        {
            if (isDraggingSlider || _vulkanPlugin?.CanSeek != true) return;
            EndGestureSeekPreview(false);
            isDraggingSlider = true;
            dragTrack = _vulkanPlugin.CurrentTrackId;
            previewSource = PlayerApp.GetVideoPlayerManager()?.ScrubSource ?? default;
            if (previewSource.Cid > 0)
            {
                var source = previewSource;
                shotLookup = StartCoroutine(PlayerApp.GetNetworkManager().Catalog.Bilibili.FetchVideoShots(
                    source.Bvid, source.Cid, result => { if (source == previewSource) shots = result; }));
            }
            smoothVelocity = 0f;
            _vulkanPlugin?.StopSendingProgress();
            _vulkanPlugin?.StopSendingTimeUpdate();
            SetSeekFeedback(true);
            ResolveTopBar()?.RefreshHoverState();
        }

        public void OnSliderEndInteract()
        {
            if (!isDraggingSlider) return;
            if (!_vulkanPlugin || dragTrack != _vulkanPlugin.CurrentTrackId) { CancelSliderInteraction(); return; }
            ClearScrubPreview();
            isDraggingSlider = false;
            if (!hoveringOnVideoProgressSlider) SetSeekFeedback(false);
            if (videoProgressSlider != null)
            {
                float val = videoProgressSlider.value;
                if (_vulkanPlugin != null && _vulkanPlugin.HasPartialSeekCap && val > _vulkanPlugin.MaxSeekProgress)
                {
                    val = _vulkanPlugin.MaxSeekProgress;
                    videoProgressSlider.SetValueWithoutNotify(val);
                }
                targetProgress = val;
                smoothedProgress = val;
                hasSmoothedProgress = true;
                smoothVelocity = 0f;
                if (_vulkanPlugin != null)
                {
                    _vulkanPlugin.SeekToPosition(targetProgress);
                }
            }
            if (_vulkanPlugin) { _vulkanPlugin.StartSendingProgress(); _vulkanPlugin.StartSendingTimeUpdate(); }
            ResolveTopBar()?.RefreshHoverState();
        }

        public void CancelSliderInteraction()
        {
            if (!isDraggingSlider) return;
            ClearScrubPreview();
            isDraggingSlider = false;
            SetSeekFeedback(false);
            if (_vulkanPlugin) { _vulkanPlugin.StartSendingProgress(); _vulkanPlugin.StartSendingTimeUpdate(); }
            ResolveTopBar()?.RefreshHoverState();
        }

        public void SetSeekAvailable(bool available)
        {
            if (!available)
            {
                EndGestureSeekPreview(false);
                CancelSliderInteraction();
                SetSeekFeedback(false);
            }
            if (videoProgressSlider) videoProgressSlider.interactable = available;
        }

        void EnsureGestureOriginMark()
        {
            if (gestureOriginMark || !videoProgressSlider || !videoProgressSlider.fillRect) return;
            var track = videoProgressSlider.fillRect.parent as RectTransform;
            if (!track) return;
            var go = new GameObject("GestureSeekOrigin", typeof(RectTransform), typeof(Image));
            go.layer = track.gameObject.layer;
            var rect = (RectTransform)go.transform;
            rect.SetParent(track, false);
            rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = Vector2.zero;
            rect.sizeDelta = new Vector2(4f, 14f);
            gestureOriginMark = go.GetComponent<Image>();
            gestureOriginMark.color = new Color(1f, 1f, 1f, .88f);
            gestureOriginMark.raycastTarget = false;
            go.SetActive(false);
        }

        internal void BeginGestureSeekPreview(long baseMs, long durationMs)
        {
            if (isDraggingSlider || _vulkanPlugin == null || !_vulkanPlugin.CanSeek) return;
            if (durationMs > 0) totalDurationOfCurrentVideo = durationMs;
            nativePosMs = baseMs;
            nativeProgress = totalDurationOfCurrentVideo > 0
                ? Mathf.Clamp01((float)((double)baseMs / totalDurationOfCurrentVideo))
                : targetProgress;
            gestureSeekPreview = true;
            gestureTrack = _vulkanPlugin.CurrentTrackId;
            if (previewSource == default)
            {
                previewSource = PlayerApp.GetVideoPlayerManager()?.ScrubSource ?? default;
                if (previewSource.Cid > 0)
                {
                    var source = previewSource;
                    shotLookup = StartCoroutine(PlayerApp.GetNetworkManager().Catalog.Bilibili.FetchVideoShots(
                        source.Bvid, source.Cid, result => { if (source == previewSource) shots = result; }));
                }
            }
            EnsureGestureOriginMark();
            if (gestureOriginMark && totalDurationOfCurrentVideo > 0)
            {
                float originNorm = Mathf.Clamp01((float)((double)baseMs / totalDurationOfCurrentVideo));
                var rect = gestureOriginMark.rectTransform;
                rect.anchorMin = rect.anchorMax = new Vector2(originNorm, .5f);
                rect.anchoredPosition = Vector2.zero;
                gestureOriginMark.gameObject.SetActive(true);
                gestureOriginMark.transform.SetAsLastSibling();
            }
            SetHoverVisual(true, .08f);
            UpdateGestureSeekPreview(baseMs, durationMs);
        }

        internal void UpdateGestureSeekPreview(long targetMs, long durationMs)
        {
            if (isDraggingSlider) return;
            if (!gestureSeekPreview) BeginGestureSeekPreview(targetMs, durationMs);
            if (!gestureSeekPreview) return;
            if (durationMs > 0) totalDurationOfCurrentVideo = durationMs;
            if (videoProgressSlider && totalDurationOfCurrentVideo > 0)
            {
                float norm = Mathf.Clamp01((float)((double)targetMs / totalDurationOfCurrentVideo));
                wasSliderHidden = false;
                targetProgress = smoothedProgress = norm;
                hasSmoothedProgress = true;
                smoothVelocity = 0f;
                videoProgressSlider.SetValueWithoutNotify(norm);
            }
            DisplayTime(targetMs);
        }

        internal void EndGestureSeekPreview(bool committed)
        {
            if (!gestureSeekPreview) return;
            gestureSeekPreview = false;
            if (!isDraggingSlider) ClearScrubPreview();
            if (gestureOriginMark) gestureOriginMark.gameObject.SetActive(false);
            if (!isDraggingSlider && !hoveringOnVideoProgressSlider) SetHoverVisual(false, .15f);
            if (!committed && !isDraggingSlider)
            {
                targetProgress = smoothedProgress = nativeProgress;
                hasSmoothedProgress = true;
                smoothVelocity = 0f;
                if (videoProgressSlider) videoProgressSlider.SetValueWithoutNotify(nativeProgress);
                DisplayTime(nativePosMs);
            }
        }

        private void OnSliderValueChanged(float val)
        {
            if (_vulkanPlugin != null && !_vulkanPlugin.CanSeek)
            {
                if (videoProgressSlider) videoProgressSlider.SetValueWithoutNotify(targetProgress);
                return;
            }
            if (_vulkanPlugin != null && _vulkanPlugin.HasPartialSeekCap && val > _vulkanPlugin.MaxSeekProgress)
            {
                val = _vulkanPlugin.MaxSeekProgress;
                if (videoProgressSlider) videoProgressSlider.SetValueWithoutNotify(val);
                if (Time.unscaledTime - lastCapFeedbackAt > 1.8f)
                {
                    lastCapFeedbackAt = Time.unscaledTime;
                    ResolveTopBar()?.ShowFeedback("3D 转换中，仅支持回拖已转进度（切 2D 可快进）", 2.0f);
                }
            }
            targetProgress = val;
            if ((isDraggingSlider || hoveringOnVideoProgressSlider) && totalDurationOfCurrentVideo > 0)
            {
                long curMs = (long)(val * totalDurationOfCurrentVideo);
                DisplayTime(curMs);
            }
        }

        public void SetTotalDuration(long durationMs)
        {
            totalDurationOfCurrentVideo = durationMs;
            UpdateTimeDisplay(0, durationMs);
        }

        public void UpdateProgressFromNative(float normalizedProgress)
        {
            nativeProgress = Mathf.Clamp01(normalizedProgress);
            if (isDraggingSlider || gestureSeekPreview) return;
            targetProgress = nativeProgress;
            if (targetProgress == 0f && videoProgressSlider)
            {
                smoothVelocity = 0;
                smoothedProgress = 0f;
                hasSmoothedProgress = true;
                videoProgressSlider.SetValueWithoutNotify(0);
            }
        }

        public void UpdateTimeDisplay(long currentMs, long durationMs)
        {
            nativePosMs = currentMs;
            if (durationMs > 0)
            {
                totalDurationOfCurrentVideo = durationMs;
            }
            if (!isDraggingSlider && !gestureSeekPreview) DisplayTime(currentMs);
        }

        void DisplayTime(long currentMs)
        {
            if (PlayerApp.GetVideoPlayerManager()?.ActiveSourceDescriptor?.IsBilibiliLive == true)
            {
                if (elapsedClock) elapsedClock.text = "直播";
                if (durationClock) durationClock.text = "";
                if (!elapsedClock && playbackTime) playbackTime.text = "直播";
                return;
            }
            string curText = FormatTimeMs(currentMs);
            if (elapsedClock)
            {
                if (elapsedClock.text != curText) elapsedClock.text = curText;
                string durText = totalDurationOfCurrentVideo > 0 ? FormatTimeMs(totalDurationOfCurrentVideo) : "–:––";
                if (durationClock && durationClock.text != durText) durationClock.text = durText;
                return;
            }
            if (playbackTime != null)
            {
                string combined = $"{curText} / {FormatTimeMs(totalDurationOfCurrentVideo)}";
                if (playbackTime.text != combined) playbackTime.text = combined;
            }
        }

        public static string FormatTimeMs(long ms)
        {
            if (ms < 0) ms = 0;
            long totalSec = ms / 1000;
            long mins = totalSec / 60;
            long secs = totalSec % 60;
            return mins >= 60 ? $"{mins / 60:D2}:{mins % 60:D2}:{secs:D2}" : $"{mins:D2}:{secs:D2}";
        }
    }
}
