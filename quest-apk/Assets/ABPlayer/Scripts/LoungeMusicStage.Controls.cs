using System;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class LoungeMusicStage
    {
        enum StageSubPanel { None = 0, Queue = 1, Themes = 2, Settings = 3 }

        const float CtrlCanvasScale = .00142f;
        const float CtrlBarWidth = 960f;
        const float CtrlBarHeight = 136f;
        const float SubPanelGap = 14f;
        const float RestoreDotWidth = 164f;
        const float RestoreDotHeight = 50f;
        const int StageQueuePerPage = 8;

        static readonly Vector3 ControlBarBaseLocalPos = new(0f, -.61f, 1.52f);
        static readonly Quaternion ControlBarLocalRot = Quaternion.Euler(22f, 0f, 0f);
        static readonly Color BarRimColor = new(.59f, .74f, .85f, .32f);
        static readonly Color BarPlateColor = new(.032f, .045f, .076f, .97f);
        static readonly Color SubPlateColor = new(.028f, .040f, .068f, .98f);
        static readonly Color BarDividerColor = new(1f, 1f, 1f, .09f);
        static readonly Color BarMutedColor = new(.72f, .78f, .86f, .90f);
        static readonly Color BarStatusColor = new(.55f, .88f, 1f, 1f);
        static readonly Color BarWarnColor = new(1f, .76f, .42f, 1f);

        float hideAt;
        float stageToastUntil;
        string stageToastText = "";
        bool stagePressedOnUi;
        long shownSecond = -1, shownDuration = -1;
        StageSubPanel activeSubPanel = StageSubPanel.None;
        int stageQueuePage;
        LoungeItem lastRenderedPendingTrack;
        TMP_Text stageQueueHeading;

        GameObject controlBarRoot;
        GameObject seizureWarning;
        bool WarningPending => seizureWarning && seizureWarning.activeSelf;
        RectTransform controlBarCanvasRect;
        RectTransform controlBarContent;
        CanvasGroup controlBarGroup;
        BoxCollider controlBarCollider;
        RayInteractable controlBarRay;
        PlayerOverlayCanvas controlBarOverlay;

        GameObject restorePillRoot;
        CanvasGroup restorePillGroup;
        TMP_Text restoreLabel;
        BoxCollider restorePillCollider;
        RayInteractable restorePillRay;

        RectTransform stageSeekFill;
        TMP_Text stageTimeLabel;
        TMP_Text stagePauseLabel;
        TMP_Text stageSongLabel;

        ABPlayer.Interaction.InputDetector boundInputDetector;

        void BuildControlBar()
        {
            // Main bottom frosted floating control bar (expands upward cleanly for Queue / Themes / Settings).
            controlBarRoot = new GameObject("StageControlBar");
            controlBarRoot.layer = 0;
            controlBarRoot.transform.SetParent(stageRoot, false);
            controlBarRoot.transform.localPosition = ControlBarBaseLocalPos;
            controlBarRoot.transform.localRotation = ControlBarLocalRot;

            controlBarGroup = controlBarRoot.AddComponent<CanvasGroup>();
            var canvas = AttachInteractiveCanvas(controlBarRoot, CtrlBarWidth, CtrlBarHeight, 20,
                out controlBarCollider, out controlBarRay, out controlBarOverlay);
            controlBarCanvasRect = (RectTransform)canvas.transform;
            controlBarContent = Rect(canvas.transform, "BarContent");
            Stretch(controlBarContent);

            // Subtle whisper pill shown only when the user hides the control bar (allows 1-click restore even without controllers).
            restorePillRoot = new GameObject("StageRestorePill");
            restorePillRoot.layer = 0;
            restorePillRoot.transform.SetParent(stageRoot, false);
            restorePillRoot.transform.localPosition = new Vector3(0f, -.68f, 1.52f);
            restorePillRoot.transform.localRotation = Quaternion.Euler(24f, 0f, 0f);
            restorePillGroup = restorePillRoot.AddComponent<CanvasGroup>();
            restorePillGroup.alpha = .72f;

            var restoreCanvas = AttachInteractiveCanvas(restorePillRoot, RestoreDotWidth, RestoreDotHeight, 20,
                out restorePillCollider, out restorePillRay, out _);
            var pillRect = Rect(restoreCanvas.transform, "RestoreBtn");
            Stretch(pillRect);
            var pillBg = RoundedSurface(pillRect, new Color(0.08f, 0.10f, 0.15f, 0.72f), RestoreDotHeight * 0.5f, true);
            AttachButton(pillRect, pillBg).onClick.AddListener(ToggleControlsVisible);
            restoreLabel = PanelText(pillRect, "Lbl", "显示播控", 22f, Color.white, center: true);
            Stretch(restoreLabel.rectTransform);
            restorePillRoot.SetActive(false);

            BindStageInputEvents();
        }

        static Canvas AttachInteractiveCanvas(
            GameObject host,
            float widthPx,
            float heightPx,
            int sortingOrder,
            out BoxCollider boxCollider,
            out RayInteractable rayInteractable,
            out PlayerOverlayCanvas overlay)
        {
            var colGo = new GameObject("Collider");
            colGo.layer = 0;
            colGo.transform.SetParent(host.transform, false);
            boxCollider = colGo.AddComponent<BoxCollider>();
            boxCollider.size = new Vector3(widthPx * CtrlCanvasScale, heightPx * CtrlCanvasScale, 0.00001f);
            boxCollider.center = Vector3.zero;

            var colSurface = colGo.AddComponent<ColliderSurface>();
            colSurface.InjectAllColliderSurface(boxCollider);
            var plane = colGo.AddComponent<PlaneSurface>();
            plane.Facing = PlaneSurface.NormalFacing.Backward;
            plane.DoubleSided = true;

            var canvasGo = new GameObject("Canvas", typeof(RectTransform));
            canvasGo.layer = 0;
            var rt = (RectTransform)canvasGo.transform;
            rt.SetParent(host.transform, false);
            rt.localPosition = Vector3.zero;
            rt.localRotation = Quaternion.identity;
            rt.localScale = Vector3.one * CtrlCanvasScale;
            rt.sizeDelta = new Vector2(widthPx, heightPx);

            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = null;
            canvas.sortingOrder = sortingOrder;
            canvasGo.AddComponent<CanvasScaler>();
            canvasGo.AddComponent<GraphicRaycaster>();
            ConfigureMusicLayer(rt, OverlayCaptureLayers.MusicControls, widthPx < 300 ? 480 : 2048, -5);
            overlay = canvasGo.GetComponent<PlayerOverlayCanvas>();

            var pointable = host.AddComponent<PointableCanvas>();
            pointable.InjectAllPointableCanvas(canvas);
            rayInteractable = host.AddComponent<RayInteractable>();
            rayInteractable.InjectAllRayInteractable(colSurface);
            rayInteractable.InjectOptionalSelectSurface(plane);
            rayInteractable.InjectOptionalPointableElement(pointable);
            return canvas;
        }

        void ResizeControlBarCanvas(float subPanelHeight)
        {
            if (!controlBarRoot || !controlBarCanvasRect || !controlBarCollider) return;
            float extraH = subPanelHeight > 0f ? (subPanelHeight + SubPanelGap) : 0f;
            float totalH = CtrlBarHeight + extraH;
            var size = new Vector2(CtrlBarWidth, totalH);
            controlBarCanvasRect.sizeDelta = size;
            controlBarCollider.size = new Vector3(CtrlBarWidth * CtrlCanvasScale, totalH * CtrlCanvasScale, 0.00001f);
            // Keep the bottom primary bar rock-steady in world space while expanding upward along local +Y.
            controlBarRoot.transform.localPosition = ControlBarBaseLocalPos
                + (ControlBarLocalRot * Vector3.up) * (extraH * 0.5f * CtrlCanvasScale);
            Physics.SyncTransforms();
            if (controlBarOverlay) controlBarOverlay.SetFixedTextureBounds(size);
        }

        void BindStageInputEvents()
        {
            if (boundInputDetector) return;
            boundInputDetector = ABPlayer.Interaction.CommonData.GetInputDetector();
            if (boundInputDetector)
            {
                boundInputDetector.OnControllerAButtonPressed.AddListener(OnStageAButtonPressed);
                boundInputDetector.OnPinchStart.AddListener(OnStagePinchStart);
                boundInputDetector.OnPinchClick.AddListener(OnStagePinchClick);
            }
        }

        bool IsPointerOverStageUi()
        {
            if (controlsVisible && controlBarRay && controlBarRay.State != InteractableState.Normal) return true;
            if (!controlsVisible && restorePillRay && restorePillRay.State != InteractableState.Normal) return true;
            var ray = boundInputDetector ? boundInputDetector.ActiveGestureRay : null;
            if (ray && (ray.HasInteractable || ray.HasCandidate)) return true;
            return false;
        }

        void OnStagePinchStart()
        {
            stagePressedOnUi = active && IsPointerOverStageUi();
        }

        void OnStagePinchClick()
        {
            if (!active || WarningPending || stagePressedOnUi || IsPointerOverStageUi()) return;
            if (ABPlayer.Interaction.CommonData.IsPanelGrabActive) return;
            if (activeSubPanel != StageSubPanel.None)
            {
                CloseSubPanel();
                Haptics.Click();
                return;
            }
            if (!audioCtrl || !audioCtrl.HasSong) return;
            audioCtrl.TogglePlayPause();
            Haptics.Click();
            ShowStageActionToast(audioCtrl.State == 3 ? "已暂停" : "继续播放");
        }

        void OnStageAButtonPressed()
        {
            if (!active || WarningPending) return;
            if (activeSubPanel != StageSubPanel.None)
            {
                CloseSubPanel();
                return;
            }
            ToggleControlsVisible();
        }

        void ShowStageActionToast(string text)
        {
            stageToastText = text ?? "";
            stageToastUntil = Time.unscaledTime + 1.45f;
            if (controlsVisible)
            {
                hideAt = Time.unscaledTime + 6f;
                RefreshControlBarDynamic();
            }
        }

        void ToggleSubPanel(StageSubPanel panel)
        {
            if (panel == StageSubPanel.Themes && inScene) panel = StageSubPanel.None;
            activeSubPanel = activeSubPanel == panel ? StageSubPanel.None : panel;
            if (activeSubPanel == StageSubPanel.Queue) SyncStageQueuePage();
            RebuildControlBar();
        }

        void CloseSubPanel()
        {
            if (activeSubPanel == StageSubPanel.None) return;
            activeSubPanel = StageSubPanel.None;
            RebuildControlBar();
        }

        void SyncStageQueuePage()
        {
            if (!audioCtrl || audioCtrl.Queue == null || audioCtrl.Track == null)
            {
                stageQueuePage = 0;
                return;
            }
            int idx = -1;
            for (int i = 0; i < audioCtrl.Queue.Count; i++)
                if (ReferenceEquals(audioCtrl.Queue[i], audioCtrl.Track)) { idx = i; break; }
            stageQueuePage = idx >= 0 ? idx / StageQueuePerPage : 0;
        }

        void OpenMusicLibraryFromStage()
        {
            Exit();
            var home = CatalogHomeView.Instance;
            if (!home) return;
            if (home.IsComicReaderOpen) home.CloseComicReader();
            var vm = PlayerApp.GetViewModel();
            if (vm != null && vm.CurrentView.Value?.ViewType != ViewModel.PlayerViewType.Search)
                vm.SwitchToSearchView();
            home.OpenLoungeMusic();
        }

        float ComputeSubPanelHeight()
        {
            if (activeSubPanel == StageSubPanel.Themes && inScene)
                activeSubPanel = StageSubPanel.None;
            return activeSubPanel switch
            {
                StageSubPanel.Queue => 328f,
                StageSubPanel.Themes => 222f,
                StageSubPanel.Settings => (audioCtrl?.Song?.Qualities != null && audioCtrl.Song.Qualities.Count > 1) ? 348f : 294f,
                _ => 0f
            };
        }

        void RebuildControlBar()
        {
            if (!controlBarContent) return;
            Clear(controlBarContent);
            stageSeekFill = null;
            stageTimeLabel = null;
            stagePauseLabel = null;
            stageSongLabel = null;
            stageQueueHeading = null;
            shownSecond = shownDuration = -1;
            lastRenderedPendingTrack = audioCtrl ? audioCtrl.PendingTrack : null;

            var style = CatalogHomeView.Instance ? CatalogHomeView.Instance.Style : CatalogAppearance.Active;
            float subH = ComputeSubPanelHeight();
            ResizeControlBarCanvas(subH);

            Button AddPill(Transform parent, string text, float x, float y, float w, float h, Action onClick,
                bool selected = false, float fontSize = 21f, bool leftAlign = false)
            {
                var b = PillButton(parent, text, onClick, style, selected, !selected, fontSize);
                Box((RectTransform)b.transform, x, y, w, h);
                if (leftAlign)
                {
                    var txt = b.GetComponentInChildren<TMP_Text>(true);
                    if (txt)
                    {
                        txt.alignment = TextAlignmentOptions.MidlineLeft;
                        txt.overflowMode = SafeEllipsis(txt.font);
                        txt.textWrappingMode = TextWrappingModes.NoWrap;
                        txt.rectTransform.offsetMin = new Vector2(14f, 0f);
                        txt.rectTransform.offsetMax = new Vector2(-14f, 0f);
                    }
                }
                return b;
            }

            // 1. Optional upward sub-panel (Queue / Scenes / Settings) with transparent gap above dock.
            if (subH > 0f)
            {
                var subRoot = Rect(controlBarContent, "StageSubPanel");
                Box(subRoot, 0f, 0f, CtrlBarWidth, subH);
                var subRim = Rect(subRoot, "SubRim");
                Stretch(subRim);
                RoundedSurface(subRim, BarRimColor, 24f, false);
                var subPlate = Rect(subRoot, "SubPlate");
                Box(subPlate, 2f, 2f, CtrlBarWidth - 4f, subH - 4f);
                RoundedSurface(subPlate, SubPlateColor, 22f, false);

                if (activeSubPanel == StageSubPanel.Queue) BuildQueueSubPanel(subRoot, subH, AddPill);
                else if (activeSubPanel == StageSubPanel.Themes) BuildThemesSubPanel(subRoot, AddPill);
                else if (activeSubPanel == StageSubPanel.Settings) BuildSettingsSubPanel(subRoot, AddPill);
            }

            // 2. Bottom Primary Control Bar (always 2 clean rows, rock-steady position).
            float dockTop = subH > 0f ? (subH + SubPanelGap) : 0f;
            var dockRoot = Rect(controlBarContent, "StageDock");
            Box(dockRoot, 0f, dockTop, CtrlBarWidth, CtrlBarHeight);

            var rim = Rect(dockRoot, "Rim");
            Stretch(rim);
            RoundedSurface(rim, BarRimColor, 24f, false);

            var plate = Rect(dockRoot, "Plate");
            Box(plate, 2f, 2f, CtrlBarWidth - 4f, CtrlBarHeight - 4f);
            RoundedSurface(plate, BarPlateColor, 22f, false);

            float r1Y = 14f, r1H = 46f;
            float r2Y = 76f, r2H = 46f;

            // Row 1: Transport + Song Title + Seek Bar + Clock.
            AddPill(dockRoot, "上曲", 18f, r1Y, 70f, r1H, () => audioCtrl?.NextTrack(-1), fontSize: 20f);
            var pauseBtn = AddPill(dockRoot, "暂停", 94f, r1Y, 86f, r1H, () => audioCtrl?.TogglePlayPause(), selected: true, fontSize: 20f);
            stagePauseLabel = pauseBtn.GetComponentInChildren<TMP_Text>(true);
            AddPill(dockRoot, "下曲", 186f, r1Y, 70f, r1H, () => audioCtrl?.NextTrack(1), fontSize: 20f);

            stageSongLabel = PanelText(dockRoot, "StageSongTitle", FormatSongSummary(), 19f, Color.white);
            stageSongLabel.textWrappingMode = TextWrappingModes.NoWrap;
            stageSongLabel.overflowMode = SafeEllipsis(stageSongLabel.font);
            Box(stageSongLabel.rectTransform, 268f, r1Y, 232f, r1H);

            float seekX = 510f, seekW = 294f;
            var seekBar = Rect(dockRoot, "StageSeekBar");
            Box(seekBar, seekX, r1Y, seekW, r1H);
            HitPlate(seekBar);
            seekBar.gameObject.AddComponent<LoungeSeekSurface>().OnRatio = r => audioCtrl?.Seek((long)(audioCtrl.DurationMs * r));

            var trackBg = Rect(seekBar, "Track");
            Box(trackBg, 0f, 19f, seekW, 8f);
            RoundedSurface(trackBg, new Color(1f, 1f, 1f, 0.18f), 4f, false);

            stageSeekFill = Rect(seekBar, "Fill");
            Box(stageSeekFill, 0f, 19f, 4f, 8f);
            RoundedSurface(stageSeekFill, new Color(0.45f, 0.82f, 1f, 1f), 4f, false);

            stageTimeLabel = PanelText(dockRoot, "StageTime", "", 19f, new Color(.88f, .92f, 1f, 1f), center: true);
            Box(stageTimeLabel.rectTransform, seekX + seekW + 6f, r1Y, 136f, r1H);

            // Subtle divider between transport row and primary action row.
            var div = Rect(dockRoot, "DockDivider");
            Box(div, 18f, 67f, CtrlBarWidth - 36f, 1f);
            Surface(div, BarDividerColor, false);

            // Row 2: Clean primary triggers (Queue / Scenes / Passthrough / Settings + Hide / Exit).
            string queueLabel = FormatQueueButtonLabel();
            AddPill(dockRoot, queueLabel, 18f, r2Y, 152f, r2H,
                () => ToggleSubPanel(StageSubPanel.Queue), selected: activeSubPanel == StageSubPanel.Queue, fontSize: 20f);

            if (!inScene)
            {
                AddPill(dockRoot, "场景 · " + LoungeStageRules.ThemeDisplayName(theme), 180f, r2Y, 204f, r2H,
                    () => ToggleSubPanel(StageSubPanel.Themes), selected: activeSubPanel == StageSubPanel.Themes, fontSize: 20f);
                AddPill(dockRoot, mrPassthrough ? "透视 · 开" : "透视", 394f, r2Y, 128f, r2H,
                    ToggleMrPassthrough, selected: mrPassthrough, fontSize: 20f);
                AddPill(dockRoot, "设置", 532f, r2Y, 104f, r2H,
                    () => ToggleSubPanel(StageSubPanel.Settings), selected: activeSubPanel == StageSubPanel.Settings, fontSize: 20f);
            }
            else
            {
                AddPill(dockRoot, "进入音乐舞台", 180f, r2Y, 186f, r2H,
                    () => SetPresentation(false), selected: true, fontSize: 20f);
                AddPill(dockRoot, "设置", 376f, r2Y, 104f, r2H,
                    () => ToggleSubPanel(StageSubPanel.Settings), selected: activeSubPanel == StageSubPanel.Settings, fontSize: 20f);
            }

            AddPill(dockRoot, "隐藏", 738f, r2Y, 96f, r2H, ToggleControlsVisible, fontSize: 20f);
            AddPill(dockRoot, "退出", 844f, r2Y, 98f, r2H, Exit, fontSize: 20f);

            ApplyControlBarVisibility();
            RefreshControlBarDynamic();
        }

        void ShowSeizureWarning()
        {
            // Keep the lyrics, effects and transport inactive together until the listener chooses.
            stageRoot.gameObject.SetActive(false);
            if (seizureWarning) { seizureWarning.SetActive(true); return; }
            seizureWarning = new GameObject("StageWarning");
            seizureWarning.SetActive(false);
            seizureWarning.transform.SetParent(transform, false);
            seizureWarning.transform.localPosition = new Vector3(0f, -.12f, 1.55f);
            seizureWarning.transform.localRotation = Quaternion.Euler(4.5f, 0f, 0f);
            var root = AttachInteractiveCanvas(seizureWarning, 920f, 336f, 20, out _, out _, out _).transform;
            var plate = Rect(root, "Plate");
            Stretch(plate);
            RoundedSurface(plate, SubPlateColor, 24f, false);

            var title = PanelText(root, "SeizureHeading", "光敏性癫痫警告", 30f, BarWarnColor);
            title.fontStyle = FontStyles.Bold;
            Box(title.rectTransform, 36f, 22f, 848f, 46f);

            var body = PanelText(root, "SeizureBody",
                "音乐舞台含有快速闪光和高对比度图案，可能诱发癫痫发作。\n" +
                "即使从未发作过，也可能受到影响。如有癫痫病史，请先咨询医生。\n" +
                "如感到头晕、视力异常或肌肉抽搐，请立即摘下头显，停止使用，\n" +
                "并在再次使用前咨询医生。",
                23f, new Color(.9f, .93f, 1f, 1f));
            body.textWrappingMode = TextWrappingModes.Normal;
            body.lineSpacing = 8f;
            Box(body.rectTransform, 36f, 76f, 848f, 154f);

            var style = CatalogHomeView.Instance ? CatalogHomeView.Instance.Style : CatalogAppearance.Active;
            var back = PillButton(root, "返回", CancelStageEntry, style, fontSize: 23f);
            var enter = PillButton(root, "我已了解，进入舞台", () => ShowPresentation(false), style, true, fontSize: 23f);
            Box((RectTransform)back.transform, 36f, 248f, 164f, 60f);
            Box((RectTransform)enter.transform, 604f, 248f, 280f, 60f);
            seizureWarning.SetActive(true);
        }

        void CancelStageEntry()
        {
            if (inScene) ShowPresentation(true);
            else Exit();
        }

        void BuildQueueSubPanel(Transform root, float panelH,
            Func<Transform, string, float, float, float, float, Action, bool, float, bool, Button> addPill)
        {
            var queue = audioCtrl?.Queue;
            int total = queue?.Count ?? 0;
            int totalPages = Math.Max(1, (total + StageQueuePerPage - 1) / StageQueuePerPage);
            stageQueuePage = Mathf.Clamp(stageQueuePage, 0, totalPages - 1);

            string qNotice = audioCtrl?.LastNotice ?? "";
            string headingText = !string.IsNullOrEmpty(qNotice)
                ? $"播放队列  ·  {qNotice}"
                : $"播放队列  ·  共 {total} 首";
            Color headingColor = string.IsNullOrEmpty(qNotice)
                ? Color.white
                : (audioCtrl != null && audioCtrl.IsLoadingTrack ? BarStatusColor : BarWarnColor);
            var title = PanelText(root, "QueueHeading", headingText, 20f, headingColor);
            title.fontStyle = FontStyles.Bold;
            Box(title.rectTransform, 22f, 12f, totalPages > 1 ? 450f : 670f, 38f);
            stageQueueHeading = title;

            float right = CtrlBarWidth - 18f;
            addPill(root, "收起", right - 82f, 11f, 82f, 38f, CloseSubPanel, false, 18f, false);
            right -= 92f;

            addPill(root, "去曲库选歌", right - 134f, 11f, 134f, 38f, OpenMusicLibraryFromStage, false, 18f, false);
            right -= 146f;

            if (totalPages > 1)
            {
                if (stageQueuePage + 1 < totalPages)
                    addPill(root, "下一页", right - 86f, 11f, 86f, 38f, () => { stageQueuePage++; RebuildControlBar(); }, false, 18f, false);
                var pg = PanelText(root, "QueuePage", $"{stageQueuePage + 1} / {totalPages}", 18f, BarMutedColor, center: true);
                Box(pg.rectTransform, right - 156f, 11f, 68f, 38f);
                if (stageQueuePage > 0)
                    addPill(root, "上一页", right - 244f, 11f, 86f, 38f, () => { stageQueuePage--; RebuildControlBar(); }, false, 18f, false);
            }

            var div = Rect(root, "SubDiv");
            Box(div, 18f, 56f, CtrlBarWidth - 36f, 1f);
            Surface(div, BarDividerColor, false);

            if (total == 0)
            {
                var empty = PanelText(root, "QueueEmpty", "当前播放队列为空，可点击右上角「去曲库选歌」", 20f, BarMutedColor, center: true);
                Box(empty.rectTransform, 40f, 140f, CtrlBarWidth - 80f, 52f);
                return;
            }

            int start = stageQueuePage * StageQueuePerPage;
            const int cols = 2;
            float colW = (CtrlBarWidth - 36f - 14f) * 0.5f;
            var pending = audioCtrl?.PendingTrack;
            for (int i = 0; i < StageQueuePerPage && start + i < total; i++)
            {
                int idx = start + i;
                var item = queue[idx];
                bool isPending = pending != null && ReferenceEquals(item, pending);
                bool isCurrent = pending == null && ReferenceEquals(item, audioCtrl.Track);
                int col = i % cols;
                int row = i / cols;
                float x = 18f + col * (colW + 14f);
                float y = 68f + row * 61f;
                string prefix = isPending ? "⏳ " : (isCurrent ? "♪ " : $"{idx + 1:00}  ");
                string suffix = string.IsNullOrWhiteSpace(item.Artist) ? "" : " · " + item.Artist;
                addPill(root, prefix + item.Label + suffix, x, y, colW, 51f,
                    () => audioCtrl?.PlayFromQueue(idx), isPending || isCurrent, 19f, true);
            }
        }

        void BuildThemesSubPanel(Transform root,
            Func<Transform, string, float, float, float, float, Action, bool, float, bool, Button> addPill)
        {
            var title = PanelText(root, "ThemesHeading", "切换场景", 21f, Color.white);
            title.fontStyle = FontStyles.Bold;
            Box(title.rectTransform, 22f, 12f, 140f, 38f);

            var hint = PanelText(root, "ThemesHint", "点选立即切换，可连续对比预览", 17f, BarMutedColor);
            Box(hint.rectTransform, 140f, 12f, 360f, 38f);

            addPill(root, "收起", CtrlBarWidth - 100f, 11f, 82f, 38f, CloseSubPanel, false, 18f, false);

            var div = Rect(root, "SubDiv");
            Box(div, 18f, 56f, CtrlBarWidth - 36f, 1f);
            Surface(div, BarDividerColor, false);

            var worldLbl = PanelText(root, "WorldRowLbl", "音乐世界", 18f, BarMutedColor);
            Box(worldLbl.rectTransform, 22f, 72f, 94f, 52f);

            var stageLbl = PanelText(root, "StageRowLbl", "视觉舞台", 18f, BarMutedColor);
            Box(stageLbl.rectTransform, 22f, 144f, 94f, 52f);

            var all = LoungeStageRules.AllThemes;
            int worldCount = 0, stageCount = 0;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] >= MusicStageTheme.EventHorizon) worldCount++;
                else stageCount++;
            }

            float startX = 122f;
            float availW = CtrlBarWidth - 18f - startX;
            int wSlot = 0, sSlot = 0;
            for (int i = 0; i < all.Length; i++)
            {
                var choice = all[i];
                bool isWorld = choice >= MusicStageTheme.EventHorizon;
                int slot = isWorld ? wSlot++ : sSlot++;
                int count = isWorld ? worldCount : stageCount;
                float gap = 10f;
                float pillW = isWorld ? ((availW - gap * (count - 1)) / Math.Max(1, count)) : 204f;
                float x = startX + slot * (pillW + gap);
                float y = isWorld ? 72f : 144f;
                addPill(root, LoungeStageRules.ThemeDisplayName(choice), x, y, pillW, 52f,
                    () => SelectTheme(choice), choice == theme, 21f, false);
            }
        }

        void BuildSettingsSubPanel(Transform root,
            Func<Transform, string, float, float, float, float, Action, bool, float, bool, Button> addPill)
        {
            var title = PanelText(root, "SettingsHeading", "舞台与声音设置", 21f, Color.white);
            title.fontStyle = FontStyles.Bold;
            Box(title.rectTransform, 22f, 12f, 260f, 38f);

            addPill(root, "收起", CtrlBarWidth - 100f, 11f, 82f, 38f, CloseSubPanel, false, 18f, false);

            var div = Rect(root, "SubDiv");
            Box(div, 18f, 56f, CtrlBarWidth - 36f, 1f);
            Surface(div, BarDividerColor, false);

            const float lblX = 22f, lblW = 86f, startX = 114f, rowH = 44f, gap = 10f;

            // Row 1: Presentation mode + Recenter (MR Passthrough now lives directly on the main bottom dock).
            float y1 = 68f;
            Box(PanelText(root, "LblMode", "呈现", 18f, BarMutedColor).rectTransform, lblX, y1, lblW, rowH);
            float x = startX;
            addPill(root, "音乐舞台", x, y1, 134f, rowH, () => SetPresentation(false), !inScene, 19f, false); x += 134f + gap;
            addPill(root, "悬浮歌词", x, y1, 134f, rowH, () => SetPresentation(true), inScene, 19f, false);
            addPill(root, "重定位", CtrlBarWidth - 134f, y1, 116f, rowH, RecenterStage, false, 19f, false);

            // Row 2: Lyric style (direct selection, no blind cycling).
            float y2 = 124f;
            Box(PanelText(root, "LblLyric", "歌词", 18f, BarMutedColor).rectTransform, lblX, y2, lblW, rowH);
            x = startX;
            var lyricModes = new[] { MusicStageLyricMode.Projection, MusicStageLyricMode.Stage, MusicStageLyricMode.Cinema, MusicStageLyricMode.Minimal };
            for (int i = 0; i < lyricModes.Length; i++)
            {
                var lm = lyricModes[i];
                addPill(root, LoungeStageRules.LyricModeDisplayName(lm), x, y2, 116f, rowH,
                    () => SetLyricMode(lm), lyricMode == lm, 19f, false);
                x += 116f + gap;
            }

            // Row 3: Manual lyric sync compensation (positive = earlier for lagging lyrics, click center to reset).
            float y3 = 180f;
            Box(PanelText(root, "LblLyricSync", "同步", 18f, BarMutedColor).rectTransform, lblX, y3, lblW, rowH);
            int offsetMs = audioCtrl ? audioCtrl.LyricOffsetMs : 0;
            x = startX;
            addPill(root, "延后0.5s", x, y3, 118f, rowH, () => { audioCtrl?.StepLyricOffsetMs(-500); RebuildControlBar(); }, false, 18f, false); x += 118f + gap;
            addPill(root, "-0.1s", x, y3, 88f, rowH, () => { audioCtrl?.StepLyricOffsetMs(-100); RebuildControlBar(); }, false, 18f, false); x += 88f + gap;
            addPill(root, LoungeStageRules.FormatLyricOffset(offsetMs), x, y3, 152f, rowH, () => { audioCtrl?.SetLyricOffsetMs(0); RebuildControlBar(); }, offsetMs != 0, 18f, false); x += 152f + gap;
            addPill(root, "+0.1s", x, y3, 88f, rowH, () => { audioCtrl?.StepLyricOffsetMs(100); RebuildControlBar(); }, false, 18f, false); x += 88f + gap;
            addPill(root, "提前0.5s", x, y3, 118f, rowH, () => { audioCtrl?.StepLyricOffsetMs(500); RebuildControlBar(); }, false, 18f, false);

            // Row 4: Spatial audio preset (direct selection).
            float y4 = 236f;
            Box(PanelText(root, "LblAudio", "音效", 18f, BarMutedColor).rectTransform, lblX, y4, lblW, rowH);
            x = startX;
            int presetCount = SpatialAudioBridge.PresetCount;
            int activePreset = SpatialAudioBridge.Preset;
            for (int i = 0; i < presetCount; i++)
            {
                int idx = i;
                string name = SpatialAudioBridge.PresetDisplayName(idx);
                float pw = Mathf.Clamp(name.Length * 22f + 44f, 96f, 140f);
                if (x + pw > CtrlBarWidth - 18f) break;
                addPill(root, name, x, y4, pw, rowH, () =>
                {
                    SpatialAudioBridge.SetPreset(idx);
                    RebuildControlBar();
                }, activePreset == idx, 19f, false);
                x += pw + gap;
            }

            // Row 5: Stream quality (when source offers multiple qualities).
            var qualities = audioCtrl?.Song?.Qualities;
            if (qualities != null && qualities.Count > 1)
            {
                float y5 = 292f;
                Box(PanelText(root, "LblQuality", "音质", 18f, BarMutedColor).rectTransform, lblX, y5, lblW, rowH);
                x = startX;
                string activeQ = audioCtrl.Song.Quality ?? "";
                for (int i = 0; i < qualities.Count; i++)
                {
                    var q = qualities[i];
                    float qw = Mathf.Clamp(q.title.Length * 22f + 44f, 96f, 156f);
                    if (x + qw > CtrlBarWidth - 18f) break;
                    string qId = q.id;
                    addPill(root, q.title, x, y5, qw, rowH, () =>
                    {
                        audioCtrl?.SwitchQuality(qId);
                        RebuildControlBar();
                    }, string.Equals(activeQ, qId, StringComparison.OrdinalIgnoreCase), 19f, false);
                    x += qw + gap;
                }
            }
        }

        string FormatSongSummary()
        {
            var song = audioCtrl?.Song;
            if (song == null) return "未播放曲目";
            string title = string.IsNullOrWhiteSpace(song.Title) ? (audioCtrl.Track?.Label ?? "未知曲目") : song.Title;
            return string.IsNullOrWhiteSpace(song.Artist) ? title : $"{title} · {song.Artist}";
        }

        string FormatQueueButtonLabel()
        {
            var queue = audioCtrl?.Queue;
            int total = queue?.Count ?? 0;
            if (total <= 0) return "队列";
            int idx = -1;
            if (audioCtrl?.Track != null)
            {
                for (int i = 0; i < total; i++)
                    if (ReferenceEquals(queue[i], audioCtrl.Track)) { idx = i; break; }
            }
            return idx >= 0 ? $"队列 · {idx + 1}/{total}" : $"队列 · {total}";
        }

        void ApplyControlBarVisibility()
        {
            hideAt = Time.unscaledTime + 6f;
            if (controlBarRoot) controlBarRoot.SetActive(controlsVisible);
            if (restorePillRoot) restorePillRoot.SetActive(!controlsVisible);
        }

        void RefreshControlBarDynamic()
        {
            if (!active) return;
            var curPending = audioCtrl ? audioCtrl.PendingTrack : null;
            string curNotice = audioCtrl ? (audioCtrl.LastNotice ?? "") : "";
            if (activeSubPanel == StageSubPanel.Queue && !ReferenceEquals(curPending, lastRenderedPendingTrack))
            {
                RebuildControlBar();
                return;
            }
            if (stageQueueHeading)
            {
                int total = audioCtrl?.Queue?.Count ?? 0;
                string headingText = !string.IsNullOrEmpty(curNotice)
                    ? $"播放队列  ·  {curNotice}"
                    : $"播放队列  ·  共 {total} 首";
                if (stageQueueHeading.text != headingText) stageQueueHeading.text = headingText;
                Color hc = string.IsNullOrEmpty(curNotice)
                    ? Color.white
                    : (audioCtrl != null && audioCtrl.IsLoadingTrack ? BarStatusColor : BarWarnColor);
                if (stageQueueHeading.color != hc) stageQueueHeading.color = hc;
            }
            if (stagePauseLabel)
            {
                if (audioCtrl && audioCtrl.IsLoadingTrack)
                {
                    stagePauseLabel.text = "切换中";
                }
                else
                {
                    int st = audioCtrl ? audioCtrl.State : 0;
                    stagePauseLabel.text = st switch { 1 => "缓冲", 2 => "暂停", 3 => "播放", 4 => "重播", _ => "播放" };
                }
            }
            if (stageSongLabel)
            {
                bool showToast = Time.unscaledTime < stageToastUntil && !string.IsNullOrEmpty(stageToastText);
                bool showNotice = !string.IsNullOrEmpty(curNotice);
                string summary = showNotice ? curNotice : (showToast ? stageToastText : FormatSongSummary());
                if (stageSongLabel.text != summary) stageSongLabel.text = summary;
                Color targetColor = showNotice
                    ? (audioCtrl != null && audioCtrl.IsLoadingTrack ? BarStatusColor : BarWarnColor)
                    : (showToast ? BarStatusColor : Color.white);
                if (stageSongLabel.color != targetColor) stageSongLabel.color = targetColor;
            }
        }

        void UpdateControlBarFrame(float dt)
        {
            if (controlBarGroup) controlBarGroup.alpha = stageFade;
            bool toastActive = Time.unscaledTime < stageToastUntil && !string.IsNullOrEmpty(stageToastText);
            if (!controlsVisible)
            {
                bool hovered = restorePillRay && (restorePillRay.State == InteractableState.Hover ||
                    restorePillRay.State == InteractableState.Select);
                bool quiet = Projected && !hovered && !toastActive && Time.unscaledTime > hideAt - 4f;
                float targetAlpha = toastActive ? .92f : (quiet ? .24f : .84f);
                restorePillGroup.alpha = Mathf.MoveTowards(restorePillGroup.alpha, targetAlpha, dt * 4f);
                restoreLabel.text = toastActive ? stageToastText : (quiet ? "· · ·" : "显示播控");
                return;
            }
            if (!audioCtrl) return;
            if (!toastActive && !string.IsNullOrEmpty(stageToastText))
            {
                stageToastText = "";
                RefreshControlBarDynamic();
            }
            // Never auto-hide while the user has an upward sub-panel open or is pointing at the bar.
            if (activeSubPanel != StageSubPanel.None ||
                (controlBarRay && controlBarRay.State != InteractableState.Normal))
            {
                hideAt = Time.unscaledTime + 6f;
            }
            if (audioCtrl.State == 2 && activeSubPanel == StageSubPanel.None && Time.unscaledTime >= hideAt)
            {
                ToggleControlsVisible();
                return;
            }
            long pos = audioCtrl.SmoothPositionMs;
            long dur = audioCtrl.DurationMs;
            if (stageSeekFill)
            {
                const float maxW = 294f;
                float w = dur <= 0 ? 4f : Mathf.Max(4f, maxW * Mathf.Clamp01((float)pos / dur));
                stageSeekFill.sizeDelta = new Vector2(w, 8f);
            }
            if (stageTimeLabel && (shownSecond != pos / 1000 || shownDuration != dur))
            {
                shownSecond = pos / 1000;
                shownDuration = dur;
                string clock = FormatStageClock(pos) + " / " + FormatStageClock(dur);
                if (stageTimeLabel.text != clock) stageTimeLabel.text = clock;
            }
        }

        static string FormatStageClock(long ms) => (ms / 60000L) + ":" + ((ms / 1000L) % 60L).ToString("00");
    }
}
