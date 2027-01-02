using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Self-contained passive VR/Flat HUD displaying real-time loading stage, elapsed wait seconds,
    /// transfer speed, and concise sanitized error notices. Never steals raycasts or pops open the
    /// main control bar during normal buffering, and hides immediately once playback is ready.
    /// </summary>
    public sealed partial class PlaybackLoadingHud : MonoBehaviour
    {
#if ABPLAYER_PICO
        // The Douyin rail (25) can now be visible at the same time as quality badges.
        const int CaptureLayer = 27;
#else
        const int CaptureLayer = 25;
#endif
        const float LoadingWidth = 560f;
        const float LoadingHeight = 56f;
        const float ErrorWidth = 620f;
        const float ErrorHeight = 80f;
        const float InitialGraceSec = 0.12f;
        const float RebufferGraceSec = 0.18f;
        const float ErrorConfirmDelaySec = 0.35f;

        static readonly Color LoadingBgColor = new Color(0.07f, 0.08f, 0.11f, 0.88f);
        static readonly Color ErrorBgColor = new Color(0.26f, 0.07f, 0.09f, 0.92f);
        static readonly Color LoadingDotColor = new Color(0.36f, 0.88f, 1.0f, 0.95f);
        static readonly Color ErrorDotColor = new Color(1.0f, 0.42f, 0.42f, 0.98f);

        MyVulkanSurfacePlugin plugin;
        PlaybackLoadingSnapshot latest = PlaybackLoadingSnapshot.Idle;
        double latestReceivedAt;
        double waitEpisodeStartAt = -1d;
        double errorReceivedAt = -1d;

        GameObject hudRoot;
        RectTransform canvasRect;
        Image backgroundImage;
        Image statusDotImage;
        TMP_Text labelText;
        CanvasGroup canvasGroup;
        PlayerOverlayCanvas overlay;
        string lastRenderedText = "";
        bool lastErrorMode;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoBootstrap()
        {
            var inst = MyVulkanSurfacePlugin.Instance;
            if (inst) inst.EnsureLoadingHudAttached();
        }

        public void Bind(MyVulkanSurfacePlugin owner)
        {
            if (plugin == owner) return;
            Unbind();
            plugin = owner;
            if (!plugin) return;
            plugin.LoadingTelemetryChanged += OnTelemetryChanged;
            OnTelemetryChanged(plugin.CurrentLoadingTelemetry);
        }

        void Unbind()
        {
            if (!plugin) return;
            plugin.LoadingTelemetryChanged -= OnTelemetryChanged;
            plugin = null;
        }

        void OnDisable()
        {
#if ABPLAYER_PICO
            EndBadges();
#endif
            waitEpisodeStartAt = -1d;
            errorReceivedAt = -1d;
            SetVisible(false);
        }

        void OnDestroy()
        {
            Unbind();
#if ABPLAYER_PICO
            if (badgeGlass) Destroy(badgeGlass);
#endif
            if (hudRoot)
            {
                Destroy(hudRoot);
                hudRoot = null;
            }
        }

        void OnTelemetryChanged(PlaybackLoadingSnapshot snapshot)
        {
            bool wasLoading = latest.IsActiveLoading;
            latest = snapshot;
            latestReceivedAt = Time.realtimeSinceStartupAsDouble;

            if (snapshot.IsActiveLoading)
            {
                errorReceivedAt = -1d;
                if (!wasLoading || waitEpisodeStartAt < 0d)
                    waitEpisodeStartAt = latestReceivedAt - (snapshot.ElapsedWaitMs / 1000.0);
            }
            else if (snapshot.Stage == PlaybackLoadingStage.Error)
            {
                waitEpisodeStartAt = -1d;
                if (errorReceivedAt < 0d) errorReceivedAt = latestReceivedAt;
            }
            else
            {
                waitEpisodeStartAt = -1d;
                errorReceivedAt = -1d;
#if ABPLAYER_PICO
                if (badgesVisible && snapshot.Stage == PlaybackLoadingStage.Ready) return;
#endif
                SetVisible(false);
            }
        }

        void LateUpdate()
        {
            if (!plugin)
            {
                var found = MyVulkanSurfacePlugin.Instance;
                if (found) Bind(found);
                else { SetVisible(false); return; }
            }

            plugin.SyncLoadingSessionLifecycle();

            bool ready = plugin.HasFrame && !plugin.IsLoading && string.IsNullOrEmpty(plugin.PlaybackError);
#if ABPLAYER_PICO
            if (!ready) EndBadges();
#endif
            if (ready)
            {
                if (latest.Stage != PlaybackLoadingStage.Idle && latest.Stage != PlaybackLoadingStage.Ready)
                {
                    latest = PlaybackLoadingSnapshot.Ready;
                    waitEpisodeStartAt = -1d;
                }
#if ABPLAYER_PICO
                if (ShowBadges()) return;
#endif
                SetVisible(false);
                return;
            }

            // Hide immediately when session is closed and no playback error remains.
            if (string.IsNullOrEmpty(plugin.currentTrackedPlaySessionId) && string.IsNullOrEmpty(plugin.PlaybackError))
            {
                SetVisible(false);
                return;
            }

            double now = Time.realtimeSinceStartupAsDouble;

            // Synchronize C#-originated errors even if native telemetry did not emit Error.
            if (!string.IsNullOrEmpty(plugin.PlaybackError) && latest.Stage != PlaybackLoadingStage.Error)
            {
                string raw = !string.IsNullOrEmpty(plugin.LastPlaybackErrorCode)
                    ? plugin.LastPlaybackErrorCode
                    : plugin.PlaybackError;
                PlaybackLoadingRules.ClassifyError(raw, out string cat, out string det);
                OnTelemetryChanged(new PlaybackLoadingSnapshot(
                    stage: PlaybackLoadingStage.Error,
                    errorCode: PlaybackLoadingRules.SanitizeErrorText(plugin.LastPlaybackErrorCode, 80),
                    errorCategory: cat,
                    errorDetail: det));
            }

            if (latest.Stage == PlaybackLoadingStage.Error)
            {
                var mgr = PlayerApp.GetVideoPlayerManager();
                if (mgr != null && !mgr.HasTerminalPlaybackError)
                {
                    // Suppress transient error flashes while VideoPlayerManager is auto-re-resolving or falling back.
                    if (mgr.IsLoadingVisual || (errorReceivedAt > 0d && (now - errorReceivedAt) < ErrorConfirmDelaySec))
                    {
                        SetVisible(false);
                        return;
                    }
                }
                RenderAndPlace(latest, isError: true, now);
                return;
            }

            if (!latest.IsActiveLoading)
            {
                if (plugin.IsLoading)
                {
                    if (waitEpisodeStartAt < 0d) waitEpisodeStartAt = now;
                    long localElapsedMs = Math.Max(0L, (long)((now - waitEpisodeStartAt) * 1000.0));
                    var fallback = new PlaybackLoadingSnapshot(
                        stage: plugin.HasFrame ? PlaybackLoadingStage.Buffering : PlaybackLoadingStage.Connecting,
                        elapsedWaitMs: localElapsedMs,
                        isSeekOrRebuffer: plugin.HasFrame,
                        isPaused: !plugin.PlaybackRequestedByUser);
                    if (localElapsedMs < (long)((plugin.HasFrame ? RebufferGraceSec : InitialGraceSec) * 1000f))
                    {
                        SetVisible(false);
                        return;
                    }
                    RenderAndPlace(fallback, isError: false, now);
                    return;
                }
                SetVisible(false);
                return;
            }

            double graceSec = latest.IsSeekOrRebuffer ? RebufferGraceSec : InitialGraceSec;
            double waitAgeSec = waitEpisodeStartAt >= 0d ? (now - waitEpisodeStartAt) : (latest.ElapsedWaitMs / 1000.0);
            if (waitAgeSec < graceSec)
            {
                SetVisible(false);
                return;
            }

            // Smoothly advance elapsed seconds between throttled native updates without inventing speed.
            long effectiveElapsedMs = latest.ElapsedWaitMs;
            if (!latest.IsPaused && latestReceivedAt > 0d)
            {
                long driftMs = Math.Max(0L, (long)((now - latestReceivedAt) * 1000.0));
                if (driftMs > 0L && driftMs < 5000L)
                    effectiveElapsedMs += driftMs;
            }

            var displaySnap = new PlaybackLoadingSnapshot(
                stage: latest.Stage,
                elapsedWaitMs: effectiveElapsedMs,
                bytesPerSec: latest.BytesPerSec,
                totalMediaBytes: latest.TotalMediaBytes,
                lastByteProgressMs: latest.LastByteProgressMs,
                lastByteAgoMs: latest.LastByteAgoMs,
                hasByteMeasurement: latest.HasByteMeasurement,
                isSeekOrRebuffer: latest.IsSeekOrRebuffer,
                isPaused: latest.IsPaused,
                timeoutExtended: latest.TimeoutExtended,
                remainingTimeoutMs: latest.RemainingTimeoutMs,
                errorCode: latest.ErrorCode,
                errorCategory: latest.ErrorCategory,
                errorDetail: latest.ErrorDetail);

            RenderAndPlace(displaySnap, isError: false, now);
        }

        void RenderAndPlace(PlaybackLoadingSnapshot snap, bool isError, double now)
        {
            string line = PlaybackLoadingRules.FormatHudLine(snap);
            if (string.IsNullOrEmpty(line))
            {
                SetVisible(false);
                return;
            }

            EnsureHudObjects();
            if (!hudRoot) return;

            if (isError != lastErrorMode)
            {
                lastErrorMode = isError;
                Vector2 sz = isError ? new Vector2(ErrorWidth, ErrorHeight) : new Vector2(LoadingWidth, LoadingHeight);
                if (canvasRect) canvasRect.sizeDelta = sz;
                if (backgroundImage) backgroundImage.color = isError ? ErrorBgColor : LoadingBgColor;
                if (statusDotImage) statusDotImage.color = isError ? ErrorDotColor : LoadingDotColor;
                if (labelText)
                {
                    labelText.textWrappingMode = isError ? TextWrappingModes.Normal : TextWrappingModes.NoWrap;
                    labelText.fontSize = isError ? 18f : 20f;
                }
            }

            if (!isError && statusDotImage)
            {
                float pulse = 0.45f + 0.55f * (0.5f + 0.5f * Mathf.Sin((float)(now * 5.0)));
                Color c = LoadingDotColor;
                c.a = pulse;
                statusDotImage.color = c;
            }

            if (!string.Equals(lastRenderedText, line, StringComparison.Ordinal))
            {
                lastRenderedText = line;
                if (labelText) labelText.text = line;
            }

            SetVisible(true);
            PositionHud();
        }

        void SetVisible(bool visible)
        {
            if (hudRoot && hudRoot.activeSelf != visible)
                hudRoot.SetActive(visible);
        }

        void EnsureHudObjects()
        {
            if (hudRoot) return;
            var style = CatalogAppearance.Active;

            hudRoot = new GameObject("PlaybackLoadingHudRoot");
            hudRoot.layer = 0;
            var pano = PlayerApp.GetPanoModeController();
            Transform commonRoot = pano && pano.flatModeParentUI ? pano.flatModeParentUI.transform.parent : null;
            if (commonRoot) hudRoot.transform.SetParent(commonRoot, false);
            hudRoot.transform.localScale = Vector3.one;
            hudRoot.SetActive(false);

            canvasRect = Rect(hudRoot.transform, "LoadingHudCanvas");
            canvasRect.sizeDelta = new Vector2(LoadingWidth, LoadingHeight);
            canvasRect.localScale = Vector3.one * 0.001f;
            canvasRect.localPosition = Vector3.zero;
            canvasRect.localRotation = Quaternion.identity;

            var canvas = canvasRect.gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 26;
            canvasRect.gameObject.AddComponent<CanvasScaler>();

            canvasGroup = canvasRect.gameObject.AddComponent<CanvasGroup>();
            canvasGroup.blocksRaycasts = false;
            canvasGroup.interactable = false;
            canvasGroup.alpha = 1f;

            overlay = canvasRect.gameObject.AddComponent<PlayerOverlayCanvas>();
            overlay._overlayEnabled = true;
            overlay.releaseOnDisable = true;
            overlay.renderInterval = 1;
            overlay.layer = 5;
            overlay.captureLayerOverride = CaptureLayer;
            ResetLoadingOverlay();
            overlay.SetComposition(OVROverlay.OverlayType.Underlay, -4);

            var bgRect = Rect(canvasRect, "Background");
            Stretch(bgRect);
            if (style && style.Pill)
            {
                backgroundImage = RoundedSurface(bgRect, LoadingBgColor, 28f, hit: false);
            }
            else
            {
                backgroundImage = bgRect.gameObject.AddComponent<Image>();
                backgroundImage.color = LoadingBgColor;
                backgroundImage.raycastTarget = false;
            }

            var dotRect = Rect(canvasRect, "StatusDot");
            dotRect.anchorMin = dotRect.anchorMax = dotRect.pivot = new Vector2(0f, 0.5f);
            dotRect.anchoredPosition = new Vector2(22f, 0f);
            dotRect.sizeDelta = new Vector2(10f, 10f);
            if (style && style.Pill)
            {
                statusDotImage = RoundedSurface(dotRect, LoadingDotColor, 5f, hit: false);
            }
            else
            {
                statusDotImage = dotRect.gameObject.AddComponent<Image>();
                statusDotImage.color = LoadingDotColor;
                statusDotImage.raycastTarget = false;
            }

            var textGo = Rect(canvasRect, "Label");
            textGo.anchorMin = Vector2.zero;
            textGo.anchorMax = Vector2.one;
            textGo.offsetMin = new Vector2(40f, 6f);
            textGo.offsetMax = new Vector2(-20f, -6f);
            var tmp = textGo.gameObject.AddComponent<TextMeshProUGUI>();
            tmp.font = (style && style.textFont) ? style.textFont : TMP_Settings.defaultFontAsset;
            tmp.fontSize = 20f;
            tmp.color = Color.white;
            tmp.richText = false;
            tmp.raycastTarget = false;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = SafeEllipsis(tmp.font);
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.text = "";
            labelText = tmp;
        }

        void ResetLoadingOverlay()
        {
            overlay.shape = PlayerOverlayCanvas.CanvasShape.Flat;
            overlay.curveRadius = 0f;
            overlay.maxTextureSize = 512;
            overlay.SetFixedTextureBounds(new Vector2(ErrorWidth, ErrorHeight));
        }

        void PositionHud()
        {
            if (!hudRoot) return;
            var eye = ScreenCurvature.ResolveEyeTransform();
            if (!eye && Camera.main) eye = Camera.main.transform;

            if (plugin && plugin.IsPanoMode.Value)
            {
                if (!eye) return;
                Quaternion orient = eye.rotation;
                Vector3 fwd = orient * Vector3.forward;
                Vector3 up = orient * Vector3.up;
                Vector3 pos = eye.position + fwd * 1.85f + up * 0.14f;
                hudRoot.transform.SetPositionAndRotation(pos, PlaceOnStart.FacingRotation(eye, pos));
                hudRoot.transform.localScale = Vector3.one;
                return;
            }

            Transform screen = Relighted.Instance ? Relighted.Instance.screenTransform : null;
            if (screen && screen.gameObject.activeInHierarchy)
            {
                Vector3 toEye = eye ? (eye.position - screen.position) : -screen.forward;
                float dist = toEye.magnitude;
                Vector3 normalTowardEye = dist > 1e-4f ? (toEye / dist) : -screen.forward;
                Vector3 pos = screen.position + normalTowardEye * 0.08f;
                Quaternion rot = eye ? PlaceOnStart.FacingRotation(eye, pos) : screen.rotation;
                float scale = dist > 0.1f ? Mathf.Clamp(dist / 1.85f, 0.7f, 2.4f) : 1f;
                hudRoot.transform.SetPositionAndRotation(pos, rot);
                hudRoot.transform.localScale = Vector3.one * scale;
                return;
            }

            if (eye)
            {
                Vector3 pos = eye.position + eye.forward * 1.8f;
                hudRoot.transform.SetPositionAndRotation(pos, PlaceOnStart.FacingRotation(eye, pos));
                hudRoot.transform.localScale = Vector3.one;
            }
        }
    }
}
