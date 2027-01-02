#if ABPLAYER_PICO
using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class PlaybackLoadingHud
    {
        [Flags]
        internal enum Badge { None = 0, Hdr = 1, Sound = 2, Sr = 4, Anime = 8, Motion = 16, Detail = 32, Stereo = 64 }

        // Only a new part or explicit user intent arms a reveal. Decoder and render changes never do.
        internal struct Debut
        {
            Badge seen, pending;
            float sampleAt, deadline;

            public void Open(float now)
            {
                seen = Badge.None;
                pending = Badge.Hdr | Badge.Sound | Badge.Sr | Badge.Anime | Badge.Motion | Badge.Detail | Badge.Stereo;
                sampleAt = now + .85f;
                deadline = now + 2.5f;
            }

            public void Enable(Badge feature, float now)
            {
                if ((feature & ~seen) == 0) return;
                pending |= feature & ~seen;
                sampleAt = now + .85f;
                deadline = now + 12f;
            }

            public bool Ready(float now) => pending != 0 && now >= sampleAt;

            public Badge Take(Badge active, Badge preparing, float now)
            {
                if (now < deadline && (pending & preparing & ~active) != 0)
                {
                    sampleAt = now + .25f;
                    return Badge.None;
                }
                var reveal = active & pending;
                seen |= reveal;
                pending = Badge.None;
                return reveal;
            }
        }

        const float CellWidth = 116f, BadgeSeconds = 2.85f;
        readonly TMP_Text[] badgeTitles = new TMP_Text[5], badgeCaptions = new TMP_Text[5];
        RectTransform badgeStrip;
        Image badgeRim;
        Material badgeGlass;
        bool badgesVisible;
        Debut debut;
        int badgePart = -1;
        float badgeStart;

        internal void FirstEnable(Badge feature) => debut.Enable(feature, Time.unscaledTime);

#if UNITY_EDITOR
        public static void CheckBadgeDebut()
        {
            var state = new Debut();
            const Badge initial = Badge.Hdr | Badge.Sound | Badge.Anime;
            state.Open(0);
            if (state.Ready(.1f) || !state.Ready(1) || state.Take(initial, 0, 1) != initial ||
                state.Take(Badge.Sr, 0, 2) != 0 || state.Take(initial, 0, 3) != 0)
                throw new InvalidOperationException("Badges repeated after fallback or recovery");
            state.Enable(Badge.Motion, 4);
            if (!state.Ready(5) || state.Take(initial, Badge.Motion, 5) != 0 || !state.Ready(6) ||
                state.Take(initial | Badge.Motion, 0, 6) != Badge.Motion)
                throw new InvalidOperationException("Badges announced unconfirmed or repeated effects");
            state.Enable(Badge.Motion, 7);
            if (state.Ready(8)) throw new InvalidOperationException("Badges repeated after re-enabling");
            state.Open(9);
            if (state.Take(initial, 0, 10) != initial) throw new InvalidOperationException("Badges missing on next part");

            for (int count = 1; count <= 5; count++)
            {
                var strip = new Vector2(count * CellWidth + 24, ErrorHeight);
                var wide = BadgeBounds(16, 9, strip);
                var tall = BadgeBounds(9, 16, strip);
                var large = BadgeBounds(64, 36, strip);
                if (!Mathf.Approximately(wide.height, .99f) || !Mathf.Approximately(wide.xMin, -7.6f) ||
                    !Mathf.Approximately(wide.yMax, 4.185f) || large.size != wide.size * 4 || large.center != wide.center * 4 ||
                    tall.xMin <= -4.5f || tall.xMax >= 4.5f || tall.center.x >= 0 || tall.yMax >= 8 || tall.yMin <= 0 ||
                    !Mathf.Approximately(tall.width / tall.height, strip.x / strip.y))
                    throw new InvalidOperationException("Effect badges must scale inside the top-left of the picture");
            }
        }
#endif

        bool ShowBadges()
        {
            var manager = PlayerApp.GetVideoPlayerManager();
            if (!manager || !manager.HasCurrentFrame || manager.IsCalibrationDemoActive)
            {
                EndBadges();
                return false;
            }
            float now = Time.unscaledTime;
            if (badgePart != manager.PlaybackPartGeneration)
            {
                EndBadges();
                badgePart = manager.PlaybackPartGeneration;
                debut.Open(now);
            }
            if (badgesVisible && now - badgeStart >= BadgeSeconds) EndBadges();
            if (!badgesVisible && debut.Ready(now)) BeginBadges(manager, now);
            if (!badgesVisible) return false;
            float age = now - badgeStart;
            float enter = Mathf.SmoothStep(0, 1, age / .32f);
            canvasGroup.alpha = enter * Mathf.SmoothStep(0, 1, (BadgeSeconds - age) / .5f);
            SetVisible(PositionBadges());
            return true;
        }

        void BeginBadges(VideoPlayerManager manager, float now)
        {
            var output = VideoEnhanceController.Instance?.CurrentDecision;
            var sr = output?.RenderedSrRoute ?? VideoEnhanceRoute.Off;
            var motion = output?.RenderedVfiRoute ?? VideoVfiRoute.Off;
            var stereo = manager.CurrentDisplayMode;
            string audio = plugin.GetPicoAudioBadge();
            Badge active = plugin.IsNativeHdrOutputActive ? Badge.Hdr : Badge.None;
            if (audio.Length > 0) active |= Badge.Sound;
            if (sr == VideoEnhanceRoute.OnDeviceAnimeCnn) active |= Badge.Anime;
            else if (sr != VideoEnhanceRoute.Off) active |= Badge.Sr;
            if (output?.RenderedSharpen == true) active |= Badge.Detail;
            if (motion != VideoVfiRoute.Off) active |= Badge.Motion;
            if (stereo != PlaybackDisplayMode.Flat2D) active |= Badge.Stereo;
            Badge preparing = manager.IsOnDevice3DWarming || manager.IsSwitching ? Badge.Stereo : Badge.None;
            if (output?.WantPcEnhanceSession == true && !VideoEnhanceController.Instance.IsPcEnhanceStreamActive)
            {
                if (output.SrRoute == VideoEnhanceRoute.PcRealtime) preparing |= Badge.Sr;
                if (output.VfiRoute == VideoVfiRoute.PcRealtime) preparing |= Badge.Motion;
            }
            var reveal = debut.Take(active, preparing, now);
            if (reveal == Badge.None) return;

            EnsureHudObjects();
            if (!badgeStrip) BuildBadgeStrip();
            int count = 0;
            void Add(string title, string caption, Color tint)
            {
                var word = badgeTitles[count];
                word.transform.parent.gameObject.SetActive(true);
                word.text = title;
                word.colorGradient = new VertexGradient(Color.white, Color.white, tint, tint);
                badgeCaptions[count++].text = caption;
            }
            if ((reveal & Badge.Hdr) != 0)
                Add(plugin.IsDv5Active ? "DV · HDR" : plugin.ActiveSourceHdrTransfer == HdrTransferKind.Hlg ? "HLG" : "HDR",
                    plugin.IsDv5Active ? "杜比视界" : "高动态范围", new Color(1f, .71f, .23f));
            if ((reveal & Badge.Sound) != 0)
                Add(audio, audio switch
                {
                    "DD" or "DD+" or "TrueHD" => "杜比音效",
                    "5.1" or "7.1" => "多声道音轨",
                    _ => "无损音频"
                }, new Color(.55f, .83f, 1f));
            bool sharp = (reveal & Badge.Detail) != 0;
            if ((reveal & Badge.Anime) != 0)
                Add("Anime4K", sharp ? "超分 · 锐化" : "动漫超分", new Color(.84f, .55f, 1f));
            else if ((reveal & Badge.Sr) != 0)
                Add(sr == VideoEnhanceRoute.PcRealtime ? "PC · SR" : "SGSR", sharp ? "超分 · 锐化" : "超分辨率", new Color(.29f, .86f, 1f));
            else if (sharp)
                Add("DETAIL", "画面锐化", new Color(.29f, .86f, 1f));
            if ((reveal & Badge.Motion) != 0)
                Add(motion == VideoVfiRoute.PcRealtime ? "PC · AI" : "MEMC", "流畅补帧", new Color(.27f, 1f, .79f));
            if ((reveal & Badge.Stereo) != 0)
                Add(stereo == PlaybackDisplayMode.PcRtx3D ? "PC · 3D" : stereo == PlaybackDisplayMode.OnDevice3D ? "AI · 3D" : "3D",
                    "立体影像", new Color(.62f, .68f, 1f));
            for (int i = count; i < badgeTitles.Length; i++) badgeTitles[i].transform.parent.gameObject.SetActive(false);
            float width = count * CellWidth + 24;
            canvasRect.sizeDelta = new Vector2(width, ErrorHeight);
            // Keep text sharp without allocating a full five-cell texture for a single effect.
            overlay.SetFixedTextureBounds(canvasRect.sizeDelta);
            overlay.maxTextureSize = Mathf.CeilToInt(width * 1.5f);
            if (badgeRim)
            {
                badgeRim.rectTransform.sizeDelta = canvasRect.sizeDelta;
                badgeGlass.SetVector("_PanelSize", new Vector4(width, ErrorHeight, 0, 0));
                badgeRim.SetMaterialDirty();
            }
            backgroundImage.enabled = statusDotImage.enabled = labelText.enabled = false;
            badgeStrip.gameObject.SetActive(true);
            badgesVisible = true;
            badgeStart = now;
        }

        void BuildBadgeStrip()
        {
            var style = CatalogAppearance.Active;
            badgeStrip = Rect(canvasRect, "Playback quality");
            Stretch(badgeStrip);
            var plate = Rect(badgeStrip, "Smoked glass");
            Stretch(plate);
            plate.sizeDelta = new Vector2(-12, -12);
            RoundedSurface(plate, new Color(.025f, .043f, .083f, .94f), 21, false);
            if (style && style.frameShader)
            {
                badgeRim = PicoEnhancementPulse.Glass(badgeStrip, style, ErrorWidth, ErrorHeight);
                badgeRim.transform.SetAsLastSibling();
                badgeGlass = badgeRim.material;
                badgeGlass.SetColor("_ColorBusy", new Color(.36f, .77f, 1f));
                badgeGlass.SetFloat("_Activity", 1);
                badgeGlass.SetFloat("_CometCount", 1);
                badgeGlass.SetFloat("_CometLength", .32f);
                badgeGlass.SetFloat("_Speed", .45f);
                badgeGlass.SetFloat("_FillStrength", .22f);
                badgeRim.enabled = true;
            }
            for (int i = 0; i < badgeTitles.Length; i++)
            {
                var cell = Rect(badgeStrip, "Feature");
                Box(cell, 12 + i * CellWidth, 0, CellWidth, ErrorHeight);
                if (i > 0)
                {
                    var line = Rect(cell, "Divider");
                    Box(line, 0, 22, 1.5f, 36);
                    Surface(line, new Color(.67f, .8f, 1, .28f), false);
                }
                var title = badgeTitles[i] = PanelText(cell, "Format", "", 22, Color.white, true);
                title.enableVertexGradient = true;
                title.fontStyle = FontStyles.Bold;
                title.characterSpacing = 2;
                Box(title.rectTransform, 0, 10, CellWidth, 31);
                var caption = badgeCaptions[i] = PanelText(cell, "Effect", "", 17, new Color(.81f, .88f, .98f), true);
                caption.characterSpacing = 4;
                Box(caption.rectTransform, 0, 42, CellWidth, 26);
            }
        }

        // Screen-local metres, measured along the arc for a curved screen.
        static Rect BadgeBounds(float width, float height, Vector2 strip)
        {
            float metresPerPixel = Mathf.Min(.11f * height / strip.y, .88f * width / strip.x);
            Vector2 size = strip * metresPerPixel;
            return new Rect(-.475f * width, .465f * height - size.y, size.x, size.y);
        }

        bool PositionBadges()
        {
            var eye = ScreenCurvature.ResolveEyeTransform();
            var screen = Relighted.GetScreenTransform();
            bool pano = plugin.IsPanoMode.Value || !screen || !screen.gameObject.activeInHierarchy;
            if (pano && !eye) return false;
            // A panorama has no screen edge. Use a view-relative 16:9 frame instead.
            var frame = pano ? eye : screen;
            var origin = pano ? eye.position + eye.forward * 1.85f : screen.position;
            var size = pano ? new Vector3(2f, 1.125f, 1f) : screen.lossyScale;
            var rect = BadgeBounds(Mathf.Abs(size.x), Mathf.Abs(size.y), canvasRect.sizeDelta);
            if (rect.height <= 0f) return false;
            float radius = pano ? 0f : plugin.ResolveDisplayedFlatCurveRadius(screen, eye);
            var center = rect.center;
            ScreenCurvatureRules.EvaluateCylinderSurfaceLocal(center.x, center.y, radius, out float x, out float y, out float z);
            var rotation = frame.rotation;
            if (radius > 0f) rotation *= Quaternion.AngleAxis(center.x / radius * Mathf.Rad2Deg, Vector3.up);
            // Keep the whole strip on a concentric surface just in front of the video.
            float lift = rect.height * .05f;
            overlay.curveRadius = Mathf.Max(0f, radius - lift);
            overlay.shape = overlay.curveRadius > 0f ? PlayerOverlayCanvas.CanvasShape.Curved : PlayerOverlayCanvas.CanvasShape.Flat;
            var root = hudRoot.transform;
            var point = origin + frame.rotation * new Vector3(x, y, z);
            root.SetPositionAndRotation(point - rotation * Vector3.forward * lift, rotation);
            float parentScale = root.parent ? Mathf.Abs(root.parent.lossyScale.y) : 1f;
            root.localScale = Vector3.one * (rect.height / (canvasRect.sizeDelta.y * canvasRect.localScale.y * Mathf.Max(.0001f, parentScale)));
            return true;
        }

        void EndBadges()
        {
            if (!badgesVisible) return;
            badgesVisible = false;
            if (!badgeStrip || !canvasGroup) return;
            badgeStrip.gameObject.SetActive(false);
            backgroundImage.enabled = statusDotImage.enabled = labelText.enabled = true;
            canvasGroup.alpha = 1;
            ResetLoadingOverlay();
            canvasRect.sizeDelta = lastErrorMode ? new Vector2(ErrorWidth, ErrorHeight) : new Vector2(LoadingWidth, LoadingHeight);
        }
    }
}
#endif
