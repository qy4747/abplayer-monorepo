using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Adaptive frosted-glass virtual environment picker bubble anchored above the
    /// bottom drag-bar dock dot (FloatingOverlayHost / Underlay -5 / PlaybackPopover layer).
    /// Automatically reflows its card grid as new environments are added to VirtualEnvironmentCatalog.
    /// </summary>
    public sealed class EnvironmentPickerPopup : MonoBehaviour
    {
        const float PadX = 24f;
        const float HeaderH = 56f;
        const float FooterH = 54f;
        const float HeaderBtnY = 12f;
        const float HeaderBtnH = 36f;
        const float HeaderBtnGap = 10f;
        const float CloseBtnW = 88f;
        const float RecenterBtnW = 82f;
        const float RescueScreenBtnW = 90f;
        const float PassthroughBtnW = 108f;
        const float FreeScreenBtnW = 138f;
        const float CardGapX = 14f;
        const float CardGapY = 14f;
        const float CardWidth = 184f;
        const float CardHeight = 136f;

        readonly List<CardSlot> cardSlots = new List<CardSlot>();
        CatalogAppearance cachedStyle;
        MyVulkanSurfacePlugin player;
        TopBarPanelView topBar;
        FloatingOverlayHost host;
        RectTransform front;
        RectTransform cardsContainer;
        Button returnFreeScreenButton;
        Button quickPassthroughButton;
        Button rescueScreenButton;
        Button recenterButton;
        Button closeButton;
        Button filmLinkButton;
        Button roamButton;
        readonly Button[] steps = new Button[8];
        bool roaming;
        Button codeRainButton;
        Button venueFreeScreenButton;
        Button occlusionButton;
        Button windowPassthroughToggleButton;
        Button windowPassthroughRedrawButton;
        Button optionalButton;
        Button sceneryButton;
        TMP_Text heading;
        int managementPage;
        string managementHint;
        bool refreshing;
        Button fireworks;
        RectTransform topDivider, bottomDivider;
        VirtualEnvironmentManager manager;
        bool showingOptional;
        CardSlot hoveredCard;
        float warmAt, dismissAt;
        TMP_Text footerStatus;
        Transform defaultAnchor;
        Vector2 currentPanelSize = new Vector2(460f, 260f);

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host?.HitCollider;

        sealed class CardSlot
        {
            public string EnvId;
            public Color AccentColor;
            public Button Button;
            public Image CardBackground;
            public Image SelectedRing;
            public TMP_Text Subtitle;
            public RectTransform Preview;
            public Image Progress;
            public float Width;
            public float Hover;
        }

        internal void Initialize(
            CatalogAppearance style,
            Transform sharedUiParent,
            MyVulkanSurfacePlugin videoPlayer,
            TopBarPanelView owner,
            Transform anchor)
        {
            cachedStyle = style ? style : CatalogAppearance.Active;
            player = videoPlayer ? videoPlayer : MyVulkanSurfacePlugin.Instance;
            topBar = owner;
            defaultAnchor = anchor;

            manager = VirtualEnvironmentManager.Instance;
            var rowCounts = ComputeLayout(manager?.Entries, out currentPanelSize);
            ComputeLayout(manager?.Catalog.GetOrderedEntries(), out var maxSize);
            maxSize = Vector2.Max(maxSize, ManagementSize);

            host = new FloatingOverlayHost(
                "Environment picker root",
                "Environment picker",
                currentPanelSize,
                maxSize,
                sortingOrderOffset: 24,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: cachedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(cachedStyle, rowCounts);

            if (manager) manager.CatalogChanged += OnCatalogChanged;
            VirtualEnvironmentManager.EnvironmentChanged += OnEnvironmentStateChanged;
            VirtualEnvironmentManager.FilmLinkChanged += OnFilmLinkStateChanged;
            FixedVenueAdapter.SeatChanged += OnSeatStateChanged;
            WindowPassthroughController.StateChanged += OnWindowPassthroughStateChanged;
            RefreshVisuals();
        }

        public void Open(Transform customAnchor = null)
        {
            if (host == null) return;
            var anchor = customAnchor ? customAnchor : defaultAnchor;
            dismissAt = 0f;
            hoveredCard = null;
            if (showingOptional) ShowPage(false);
            roaming = false;
            RefreshVisuals();
            host.Open(this, player, anchor, placeAbove: true);
        }

        public void Toggle(Transform customAnchor = null)
        {
            if (IsOpen) Close();
            else Open(customAnchor);
        }

        public bool Close() => host != null && host.Close(this);

        void OnDisable()
        {
            if (IsOpen) Close();
        }

        int nextLabel;
        readonly List<TMP_Text> warmLabels = new();

        // Resolve missing TMP glyphs one label at a time instead of during the first popup draw.
        void WarmNextLabel()
        {
            if (nextLabel < 0 || !front || Time.unscaledDeltaTime > .015f || (manager && manager.IsTransitioning)) return;
            var home = CatalogHomeView.Instance;
            if (!home || !home.Presentation || home.Presentation.State != CatalogPlaybackTransition.Phase.Library ||
                !home.Grid || !home.Grid.isActiveAndEnabled || Mathf.Abs(home.Grid.velocity.y) > 1f) return;
            // Include the header and action labels, even while the overlay is inactive.
            if (nextLabel == 0) front.GetComponentsInChildren(true, warmLabels);
            if (nextLabel < warmLabels.Count)
            {
                var label = warmLabels[nextLabel++];
                if (label) _ = label.preferredWidth;
            }
            if (nextLabel >= warmLabels.Count) nextLabel = -1;
        }

        void LateUpdate()
        {
            if (!IsOpen)
            {
                WarmNextLabel();
                return;
            }
            nextLabel = -1;
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (player && player.IsPanoMode != null && player.IsPanoMode.Value)
            {
                Close();
                return;
            }
            host.PlaceAtAnchor(player);
            float now = Time.unscaledTime;
            if (hoveredCard != null && now >= warmAt)
            {
                warmAt = float.PositiveInfinity;
                var mgr = VirtualEnvironmentManager.Instance;
                if (mgr) mgr.WarmEnvironment(mgr.Catalog.FindById(hoveredCard.EnvId));
            }
            foreach (var slot in cardSlots)
            {
                float target = slot == hoveredCard ? 1f : 0f;
                if (slot.Hover == target) continue;
                slot.Hover = Mathf.MoveTowards(slot.Hover, target, Time.unscaledDeltaTime / .14f);
                float lift = Mathf.SmoothStep(0f, 1f, slot.Hover);
                // Grow only the image. Keep the hit target and the text completely still.
                Box(slot.Preview, 10f - 3f * lift, 14f - 2f * lift, slot.Width - 20f + 6f * lift, 58f + 3f * lift);
                TintCard(slot);
            }
            if (dismissAt > 0f && now >= dismissAt)
            {
                float t = Mathf.Clamp01((now - dismissAt) / .14f);
                host.FrontAlpha.alpha = 1f - Mathf.SmoothStep(0f, 1f, t);
                if (t >= 1f) Close();
            }
        }

        static List<int> ComputeLayout(IReadOnlyList<VirtualEnvironmentDescriptor> entries, out Vector2 panelSize)
        {
            int count = entries?.Count ?? 0;
            // The catalog sorts fixed venues after free-screen environments. Balance
            // each group independently so adding a seat does not move the ocean cards.
            int firstVenue = count;
            while (firstVenue > 0 && VirtualEnvironmentManager.IsFixedVenueDescriptor(entries[firstVenue-1]))
                firstVenue--;
            var rowCounts = new List<int>();
            int cols = 2;
            void AddRows(int remaining)
            {
                const int maxCols = 6;
                for (int n = (remaining + maxCols - 1) / maxCols; n > 0; --n)
                {
                    int rowCount = (remaining + n - 1) / n;
                    rowCounts.Add(rowCount);
                    remaining -= rowCount;
                    cols = Mathf.Max(cols, rowCount);
                }
            }
            AddRows(firstVenue);
            AddRows(count - firstVenue);
            if (rowCounts.Count == 0) rowCounts.Add(1);

            int rows = rowCounts.Count;
            float gridW = cols * CardWidth + (cols - 1) * CardGapX;
            float gridH = rows * CardHeight + (rows - 1) * CardGapY;
            float width = Mathf.Clamp(gridW + PadX * 2f, 760f, 1024f);
            float height = HeaderH + 14f + gridH + 16f + FooterH + 14f;
            panelSize = new Vector2(width, height);
            return rowCounts;
        }

        void BuildBody(CatalogAppearance style, List<int> rowCounts)
        {
            float w = currentPanelSize.x;
            float h = currentPanelSize.y;
            Color ink = style ? style.ink : Color.white;
            Color muted = style ? style.muted : new Color(1f, 1f, 1f, 0.72f);

            sceneryButton = PillButton(front, "只看风景", () =>
            {
                Haptics.Click();
                Close();
                UIController.GetInstance()?.HidePanels();
            }, style, false, false, 15.5f);
            heading = PanelText(front, "EnvHeading", "空间环境", 21f, ink);
            if (style && style.cardTemplate && style.cardTemplate.Title)
                heading.font = style.cardTemplate.Title.font;
            heading.fontStyle = FontStyles.Bold;
            Box(heading.rectTransform, PadX, 14f, 140f, 34f);
            optionalButton = PillButton(front, "可导入", () =>
            {
                if (!manager) return;
                Haptics.Click();
                managementHint = null;
                managementPage = 0;
                refreshing = false;
                ShowPage(!showingOptional);
            }, style, false, false, 15.5f);
            optionalButton.name = "EnvOptional";
            Box((RectTransform)optionalButton.transform, PadX + 106f, HeaderBtnY, 120f, HeaderBtnH);
            fireworks = PillButton(front, "烟花", () =>
            {
                if (!manager || !manager.SupportsLakeFireworks) return;
                Haptics.Click();
                manager.SetLakeFireworks(!manager.LakeFireworks);
                topBar?.ShowFeedback(manager.LakeFireworks ? "烟花已开 · 仅在空闲时燃放" : "烟花已关", 2f);
                RefreshVisuals();
            }, style, false, false, 15.5f);
            fireworks.name = "EnvLakeFireworks";

            returnFreeScreenButton = PillButton(front, "返回自由屏幕", OnReturnFreeScreenClicked, style, true, false, 15.5f);
            returnFreeScreenButton.name = "EnvReturnFreeScreenButton";

            quickPassthroughButton = PillButton(front, "返回透视", OnQuickPassthroughClicked, style, false, false, 15.5f);
            quickPassthroughButton.name = "EnvQuickPassthroughButton";

            rescueScreenButton = PillButton(front, "拉回眼前", OnRescueScreenClicked, style, false, false, 15.5f);
            rescueScreenButton.name = "EnvRescueScreenButton";

            recenterButton = PillButton(front, "回正", () =>
            {
                Haptics.Click();
                VirtualEnvironmentManager.Instance?.RefreshAnchorToCurrentViewer();
                topBar?.ShowFeedback("已回正视角", 1.5f);
            }, style, false, false, 15.5f);
            recenterButton.name = "EnvRecenterButton";

            closeButton = PillButton(front, "× 关闭", () =>
            {
                Haptics.Click();
                Close();
            }, style, false, false, 15.5f);
            closeButton.name = "EnvCloseButton";
            LayoutHeaderActions(false, false);

            topDivider = Rect(front, "TopDivider");
            Box(topDivider, PadX, HeaderH, w - PadX * 2f, 1.5f);
            Surface(topDivider, new Color(1f, 1f, 1f, 0.16f), false, null);

            float gridTop = HeaderH + 14f;
            int rows = rowCounts.Count;
            float gridH = rows * CardHeight + (rows - 1) * CardGapY;
            cardsContainer = Rect(front, "CardsGrid");
            Box(cardsContainer, PadX, gridTop, w - PadX * 2f, gridH);

            RebuildCards(style, rowCounts);

            float footerDividerY = gridTop + gridH + 14f;
            bottomDivider = Rect(front, "BottomDivider");
            Box(bottomDivider, PadX, footerDividerY, w - PadX * 2f, 1.5f);
            Surface(bottomDivider, new Color(1f, 1f, 1f, 0.16f), false, null);

            filmLinkButton = PillButton(front, "电影氛围联动", () =>
            {
                Haptics.Click();
                var mgr = VirtualEnvironmentManager.Instance;
                if (mgr) mgr.SetFilmLinkEnabled(!mgr.FilmLinkEnabled);
            }, style, true, false, 15.5f);
            filmLinkButton.name = "EnvFilmLinkToggle";

            codeRainButton = PillButton(front, "代码雨", () =>
            {
                Haptics.Click();
                var mgr = VirtualEnvironmentManager.Instance;
                if (mgr) mgr.SetCodeRainEnabled(!mgr.CodeRainEnabled);
                RefreshVisuals();
            }, style, false, false, 15.5f);
            codeRainButton.name = "EnvCodeRainToggle";

            venueFreeScreenButton = PillButton(front, "解锁自由屏", OnToggleVenueFreeScreenClicked, style, false, false, 15.5f);
            venueFreeScreenButton.name = "EnvVenueFreeScreenToggle";

            occlusionButton = PillButton(front, "真实遮挡", () =>
            {
                Haptics.Click();
                string message = EnvironmentScreenHole.ToggleOcclusion();
                topBar?.ShowFeedback(message);
                RefreshVisuals();
            }, style, false, false, 15.5f);
            occlusionButton.name = "EnvScreenOcclusion";

            windowPassthroughToggleButton = PillButton(front, "透视窗 · 关", () =>
            {
                Haptics.Click();
                var ctrl = WindowPassthroughController.EnsureCreated();
                if (ctrl != null && ctrl.ToggleWindow(out string message) && !string.IsNullOrEmpty(message))
                    topBar?.ShowFeedback(message, 2.2f, peekInImmersive: true);
                RefreshVisuals();
            }, style, false, false, 15.5f);
            windowPassthroughToggleButton.name = "EnvWindowPassthroughToggle";

            windowPassthroughRedrawButton = PillButton(front, "重绘窗", () =>
            {
                Haptics.Click();
                var ctrl = WindowPassthroughController.EnsureCreated();
                if (ctrl == null)
                {
                    RefreshVisuals();
                    return;
                }
                if (ctrl.BeginRedraw(out string message))
                {
                    Close();
                    if (!string.IsNullOrEmpty(message))
                        topBar?.ShowFeedback(message, 2.4f, peekInImmersive: true);
                    return;
                }
                if (!string.IsNullOrEmpty(message))
                    topBar?.ShowFeedback(message, 2.4f, peekInImmersive: true);
                RefreshVisuals();
            }, style, false, false, 15.5f);
            windowPassthroughRedrawButton.name = "EnvWindowPassthroughRedraw";

            roamButton = PillButton(front, "漫游", () => { roaming = true; RefreshVisuals(); }, style, false, false, 16);
            roamButton.name = "EnvRoam";
            string[] actions = { "前进", "后退", "左移", "右移", "升高", "降低", "原位", "完成" };
            Vector3[] directions = { Vector3.forward, Vector3.back, Vector3.left, Vector3.right,
                Vector3.up, Vector3.down, Vector3.zero };
            for (int i = 0; i < steps.Length; i++)
            {
                int action = i;
                steps[i] = PillButton(front, actions[i], () =>
                {
                    if (!roaming) return;
                    Haptics.Click();
                    if (action == directions.Length) { roaming = false; RefreshVisuals(); }
                    else if (manager) manager.StepViewer(directions[action]);
                }, style, i == steps.Length - 1, false, 16);
                steps[i].name = "EnvStep" + i;
            }
            footerStatus = PanelText(front, "EnvFooterStatus", "", 14.5f, muted);
            footerStatus.alignment = TextAlignmentOptions.MidlineRight;
        }

        IReadOnlyList<VirtualEnvironmentDescriptor> VisibleEntries =>
            manager ? (showingOptional ? manager.OptionalEntries : manager.Entries) : null;

        void OnCatalogChanged()
        {
            if (showingOptional)
            {
                if (!IsOpen) return;
                if (refreshing)
                {
                    refreshing = false;
                    managementHint = $"已刷新 · 可用 {manager.Entries.Count} 个环境（含透视），待导入或校验 {manager.OptionalEntries.Count} 个";
                }
                BuildSceneManager();
                RefreshVisuals();
                return;
            }
            var entries = VisibleEntries;
            if (cardSlots.Count == entries.Count)
            {
                int i = 0;
                while (i < entries.Count && cardSlots[i].EnvId == entries[i].id) i++;
                if (i == entries.Count)
                {
                    RefreshVisuals(); // Transfer progress never rebuilds hit targets.
                    return;
                }
            }
            ShowPage(showingOptional && manager.OptionalEntries.Count > 0);
        }

        void ShowPage(bool optional)
        {
            showingOptional = optional;
            hoveredCard = null;
            var rows = ComputeLayout(VisibleEntries, out currentPanelSize);
            float gridHeight = rows.Count * (CardHeight + CardGapY) - CardGapY;
            if (optional)
            {
                currentPanelSize = ManagementSize;
                gridHeight = currentPanelSize.y - HeaderH - FooterH - 44f;
            }
            host.SetSize(currentPanelSize);
            float width = currentPanelSize.x - 2f * PadX;
            float footerY = HeaderH + 14f + gridHeight + 26f;
            Box(topDivider, PadX, HeaderH, width, 1.5f);
            Box(cardsContainer, PadX, HeaderH + 14f, width, gridHeight);
            Box(bottomDivider, PadX, footerY - 12f, width, 1.5f);
            if (optional) BuildSceneManager();
            else
                RebuildCards(cachedStyle, rows);
            RefreshVisuals();
        }

        static readonly Vector2 ManagementSize = new(960, 600);

        void BuildSceneManager(string confirmId = null)
        {
            cardSlots.Clear();
            Clear(cardsContainer);
            var scenes = manager.Catalog.GetOrderedEntries();
            scenes.RemoveAll(s => s.isPassthrough);
            const int count = 6;
            int pages = Mathf.Max(1, (scenes.Count + count - 1) / count);
            managementPage = Mathf.Clamp(managementPage, 0, pages - 1);
            var packages = manager.Packages;
            Button ActionAt(string label, float x, float y, float w, Action action)
            {
                var button = PillButton(cardsContainer, label, () => { Haptics.Click(); action(); }, cachedStyle, false, false, 16);
                Box((RectTransform)button.transform, x, y, w, 42);
                return button;
            }
            void TextAt(string value, float x, float y, float w, Color color)
            {
                var text = PanelText(cardsContainer, "Scene info", value, 17, color);
                Box(text.rectTransform, x, y, w, 42);
            }
            void Change(VirtualEnvironmentDescriptor scene, Action action, string done)
            {
                if (!manager.CanManage(scene)) managementHint = "请先切到其他场景，等切换完成再操作";
                else
                {
                    try { action(); managementHint = done; }
                    catch (InvalidOperationException e) { managementHint = e.Message; }
                    catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
                    {
                        managementHint = "操作失败，请检查场景目录权限或刷新后重试";
                    }
                }
                BuildSceneManager();
            }
            ActionAt("刷新导入", 0, 0, 122, () =>
            {
                refreshing = true;
                managementHint = "正在扫描 ABPlayerScenes 中的 .abscene 场景包…";
                packages.RequestRefresh();
                BuildSceneManager();
            }).interactable = packages != null && !refreshing;
            TextAt($"共 {scenes.Count} 个场景    {managementPage + 1} / {pages}", 148, 0, 360, cachedStyle.muted);
            ActionAt("上一页", 670, 0, 112, () => { managementPage--; BuildSceneManager(); }).interactable = managementPage > 0;
            ActionAt("下一页", 800, 0, 112, () => { managementPage++; BuildSceneManager(); }).interactable = managementPage + 1 < pages;
            for (int i = 0; i < count && managementPage * count + i < scenes.Count; i++)
            {
                var scene = scenes[managementPage * count + i];
                float y = 69 + 63 * i;
                var state = manager.Status(scene);
                bool hidden = state == SceneAvailability.Hidden;
                string file = packages?.PackageFile(scene.id);
                bool confirm = scene.id == confirmId && !string.IsNullOrEmpty(file);
                var line = Rect(cardsContainer, "Divider");
                Box(line, 0, y - 11, 912, 1);
                Surface(line, new Color(1, 1, 1, .14f), false);
                TextAt(scene.displayName, 6, y, 264, cachedStyle.ink);
                if (confirm)
                {
                    TextAt("删除后须重新导入", 285, y, 260, new Color(1f, .7f, .45f));
                    ActionAt("确认删除", 572, y, 140, () => Change(scene,
                        () => packages.DeletePackage(scene.id, file), "已删除场景包 · " + scene.displayName));
                    ActionAt("取消", 730, y, 182, () => BuildSceneManager());
                    continue;
                }
                string info = state switch
                {
                    SceneAvailability.Hidden => "已隐藏",
                    SceneAvailability.Transferring => $"正在导入 · {manager.TransferPercent(scene.id)}%",
                    SceneAvailability.Invalid => "包不匹配 · 请重新导入",
                    SceneAvailability.Missing => "未导入",
                    _ => scene == manager.TargetDescriptor ? "使用中 · 请先切换" : scene.IsExternal ? "外部场景包" : "内置场景"
                };
                TextAt(info, 285, y, 272, cachedStyle.muted);
                if (refreshing || packages == null || scene == manager.TargetDescriptor || (!hidden && state != SceneAvailability.Ready)) continue;
                ActionAt(hidden ? "恢复" : "隐藏", 572, y, 140, () => Change(scene,
                    () => packages.SetHidden(scene.id, !hidden), (hidden ? "已恢复 · " : "已隐藏 · ") + scene.displayName));
                if (scene.IsExternal && !string.IsNullOrEmpty(file))
                    ActionAt("删除外部包", 730, y, 182, () => BuildSceneManager(scene.id));
            }
            footerStatus.text = confirmId != null ? "仅删除当前场景包 · " + packages?.PackageFile(confirmId) :
                managementHint ?? $"把 .abscene 放进 Android/data/{Application.identifier}/files/ABPlayerScenes 后点「刷新导入」";
        }

        void RebuildCards(CatalogAppearance style, List<int> rowCounts)
        {
            warmLabels.Clear();
            nextLabel = 0;
            cardSlots.Clear();
            Clear(cardsContainer);

            var entries = VisibleEntries;
            if (entries == null || entries.Count == 0) return;

            float availW = currentPanelSize.x - PadX * 2f;

            int i = 0;
            for (int row = 0; row < rowCounts.Count; row++)
            for (int col = 0; col < rowCounts[row]; col++, i++)
            {
                var desc = entries[i];
                if (!desc) continue;

                int rowCols = rowCounts[row];
                float cardW = Mathf.Min(244f, (availW - (rowCols - 1) * CardGapX) / rowCols);
                float x = (availW - rowCols * cardW - (rowCols - 1) * CardGapX) * .5f + col * (cardW + CardGapX);
                float y = row * (CardHeight + CardGapY);

                var cardRoot = Rect(cardsContainer, "EnvCard_" + desc.id);
                Box(cardRoot, x, y, cardW, CardHeight);

                var bg = RoundedSurface(cardRoot, new Color(1f, 1f, 1f, 0.08f), 16f, true);
                var btn = cardRoot.gameObject.AddComponent<Button>();
                btn.targetGraphic = bg;
                var colors = btn.colors;
                colors.normalColor = Color.white;
                colors.highlightedColor = new Color(1.12f, 1.12f, 1.15f, 1f);
                colors.pressedColor = new Color(0.88f, 0.90f, 0.95f, 1f);
                colors.fadeDuration = 0.08f;
                btn.colors = colors;

                string capturedId = desc.id;
                btn.onClick.AddListener(() =>
                {
                    Haptics.Click();
                    if (showingOptional)
                    {
                        topBar?.ShowFeedback("用 USB 连接电脑，在「头显 → 场景管理」导入", 2.5f);
                        return;
                    }
                    if (desc.usesRoomWindows && Relighted.Instance && Relighted.Instance.RoomProvider)
                        Relighted.Instance.RoomProvider.RequestOcclusionRoom();
                    if (VirtualEnvironmentManager.Instance?.SelectEnvironment(capturedId) == true)
                        ScheduleDismissAfterSelect();
                });

                // Accent highlight strip / ring for selected state
                var ringRect = Rect(cardRoot, "SelectedRing");
                Box(ringRect, 6f, 6f, cardW - 12f, 5f);
                var ringImg = RoundedSurface(ringRect, desc.accentColor, 3f, false);
                ringImg.enabled = false;

                // Preview banner area (thumbnail sprite or atmospheric accent swatch)
                var bannerRect = Rect(cardRoot, "PreviewBanner");
                Box(bannerRect, 10f, 14f, cardW - 20f, 58f);
                if (desc.thumbnail)
                {
                    // The 4- and 6-column rows share a height. Crop full images to
                    // the banner, including when hovering, without distorting them.
                    var sprite = desc.thumbnail;
                    var texture = sprite.texture;
                    if (!sprite.packed && sprite.rect.size == new Vector2(texture.width, texture.height))
                    {
                        var thumb = bannerRect.gameObject.AddComponent<RawImage>();
                        thumb.texture = texture;
                        thumb.raycastTarget = false;
                        bannerRect.gameObject.AddComponent<AutoRawImageCropper>();
                    }
                    else Surface(bannerRect, Color.white, false, sprite).preserveAspect = true;
                }
                else
                {
                    Color swatch = desc.isPassthrough
                        ? new Color(0.62f, 0.68f, 0.78f, 0.24f)
                        : new Color(desc.transitionVeilColor.r * 1.4f + desc.accentColor.r * 0.25f,
                                    desc.transitionVeilColor.g * 1.4f + desc.accentColor.g * 0.25f,
                                    desc.transitionVeilColor.b * 1.4f + desc.accentColor.b * 0.25f, 0.92f);
                    RoundedSurface(bannerRect, swatch, 10f, false);

                    var orb = Rect(bannerRect, "AccentOrb");
                    Box(orb, (cardW - 20f) * 0.5f - 14f, 15f, 28f, 28f);
                    RoundedSurface(orb, desc.accentColor, 14f, false);
                }

                var title = PanelText(cardRoot, "Title", desc.displayName, 17f, style ? style.ink : Color.white, center: false);
                if (style && style.cardTemplate && style.cardTemplate.Title)
                    title.font = style.cardTemplate.Title.font;
                title.fontStyle = FontStyles.Bold;
                title.alignment = TextAlignmentOptions.MidlineLeft;
                title.textWrappingMode = TextWrappingModes.NoWrap;
                title.overflowMode = SafeEllipsis(title.font);
                Box(title.rectTransform, 12f, 75f, cardW - 24f, 28f);

                var sub = PanelText(cardRoot, "Subtitle", desc.subtitle, 13f,
                    style ? style.muted : new Color(1f, 1f, 1f, 0.76f), center: false);
                sub.alignment = TextAlignmentOptions.MidlineLeft;
                sub.textWrappingMode = TextWrappingModes.NoWrap;
                sub.overflowMode = SafeEllipsis(sub.font);
                if (cardW < 160f)
                {
                    sub.enableAutoSizing = true;
                    sub.fontSizeMin = 11f;
                    sub.fontSizeMax = 13f;
                }
                Box(sub.rectTransform, 12f, 103f, cardW - 24f, 24f);

                var slot = new CardSlot
                {
                    Width = cardW,
                    Preview = bannerRect,
                    EnvId = desc.id,
                    AccentColor = desc.accentColor,
                    Button = btn,
                    CardBackground = bg,
                    SelectedRing = ringImg,
                    Subtitle = sub
                };
                if (showingOptional)
                {
                    var bar = Rect(cardRoot, "TransferProgress");
                    Box(bar, 10f, 68f, cardW - 20f, 4f);
                    slot.Progress = Surface(bar, desc.accentColor, false, null);
                }
                cardSlots.Add(slot);
                cardRoot.gameObject.AddComponent<CatalogHover>().Change = entered =>
                {
                    if (entered)
                    {
                        hoveredCard = slot;
                        warmAt = Time.unscaledTime + .12f;
                    }
                    else if (hoveredCard == slot) hoveredCard = null;
                };
            }
        }

        static void TintCard(CardSlot slot)
        {
            var tint = slot.AccentColor;
            tint.a = .30f;
            Color resting = slot.SelectedRing.enabled
                ? Color.Lerp(new Color(.18f, .20f, .26f, .48f), tint, .34f)
                : new Color(1f, 1f, 1f, .08f);
            slot.CardBackground.color = Color.Lerp(resting, tint, .68f * slot.Hover);
        }

        void ScheduleDismissAfterSelect()
        {
            // Accept another click during the fade. A passing ray alone must
            // not reopen the panel over the arriving scene.
            host.FrontAlpha.alpha = 1f;
            dismissAt = Time.unscaledTime + .16f;
        }

        void OnReturnFreeScreenClicked()
        {
            Haptics.Click();
            var mgr = VirtualEnvironmentManager.Instance;
            if (mgr == null || !mgr.ReturnToFreeScreen()) return;
            var dest = mgr.TargetDescriptor;
            string note = dest && !dest.isPassthrough
                ? $"已返回自由屏幕 · {dest.displayName}"
                : "已返回自由屏幕";
            topBar?.ShowFeedback(note, 1.8f);
            ScheduleDismissAfterSelect();
            RefreshVisuals();
        }

        void OnToggleVenueFreeScreenClicked()
        {
            Haptics.Click();
            if (!FixedVenueAdapter.IsInFixedVenue) return;
            bool nextUnlocked = !FixedVenueAdapter.IsFreeScreenUnlocked;
            if (!FixedVenueAdapter.SetFreeScreenUnlocked(nextUnlocked)) return;
            topBar?.ShowFeedback(nextUnlocked ? "已解锁自由屏 · 保留氛围联动" : "已回到固定银幕", 1.8f);
            RefreshVisuals();
        }

        void OnQuickPassthroughClicked()
        {
            Haptics.Click();
            var mgr = VirtualEnvironmentManager.Instance;
            if (mgr == null || !mgr.ReturnToPassthrough()) return;
            topBar?.ShowFeedback("已切换至透视空间", 1.8f);
            ScheduleDismissAfterSelect();
            RefreshVisuals();
        }

        void OnRescueScreenClicked()
        {
            Haptics.Click();
            if (!PlaceOnStart.RescueFreeScreen()) return;
            host?.PlaceAtAnchor(player);
            topBar?.ShowFeedback("屏幕已拉回眼前", 1.8f);
            RefreshVisuals();
        }

        void LayoutHeaderActions(bool inVirtualEnv, bool inFixedVenue)
        {
            bool showRescue = !FixedVenueAdapter.IsSeated;
            bool compactRight = inFixedVenue && showRescue && currentPanelSize.x < 860f;
            float gap = compactRight ? 6f : HeaderBtnGap;
            float closeW = compactRight ? 76f : CloseBtnW;
            float recenterW = compactRight ? 64f : RecenterBtnW;
            float rescueW = compactRight ? 84f : RescueScreenBtnW;
            float passthroughW = compactRight ? 86f : PassthroughBtnW;
            float freeScreenW = compactRight ? 114f : FreeScreenBtnW;

            float cursorRight = currentPanelSize.x - PadX;
            if (closeButton)
            {
                cursorRight -= closeW;
                Box((RectTransform)closeButton.transform, cursorRight, HeaderBtnY, closeW, HeaderBtnH);
            }
            if (recenterButton)
            {
                recenterButton.gameObject.SetActive(inVirtualEnv);
                if (inVirtualEnv)
                {
                    cursorRight -= gap + recenterW;
                    Box((RectTransform)recenterButton.transform, cursorRight, HeaderBtnY, recenterW, HeaderBtnH);
                }
            }
            if (rescueScreenButton)
            {
                rescueScreenButton.gameObject.SetActive(showRescue);
                if (showRescue)
                {
                    cursorRight -= gap + rescueW;
                    Box((RectTransform)rescueScreenButton.transform, cursorRight, HeaderBtnY, rescueW, HeaderBtnH);
                }
            }
            if (quickPassthroughButton)
            {
                quickPassthroughButton.gameObject.SetActive(inVirtualEnv);
                if (inVirtualEnv)
                {
                    cursorRight -= gap + passthroughW;
                    Box((RectTransform)quickPassthroughButton.transform, cursorRight, HeaderBtnY, passthroughW, HeaderBtnH);
                }
            }
            if (returnFreeScreenButton)
            {
                returnFreeScreenButton.gameObject.SetActive(inFixedVenue);
                returnFreeScreenButton.interactable = inFixedVenue;
                SetPillSelected(returnFreeScreenButton, inFixedVenue);
                if (inFixedVenue)
                {
                    cursorRight -= gap + freeScreenW;
                    Box((RectTransform)returnFreeScreenButton.transform, cursorRight, HeaderBtnY, freeScreenW, HeaderBtnH);
                }
            }
        }

        void OnEnvironmentStateChanged(VirtualEnvironmentDescriptor _)
        {
            roaming = false;
            if (showingOptional && IsOpen) BuildSceneManager();
            RefreshVisuals();
        }
        void OnFilmLinkStateChanged(bool _) => RefreshVisuals();
        void OnSeatStateChanged() => RefreshVisuals();
        void OnWindowPassthroughStateChanged() => RefreshVisuals();

        public void RefreshVisuals()
        {
            var mgr = VirtualEnvironmentManager.Instance;
            if (optionalButton && mgr)
            {
                optionalButton.GetComponentInChildren<TMP_Text>(true).text = showingOptional ? "返回场景" : "场景管理";
                SetPillSelected(optionalButton, showingOptional);
            }
            var current = mgr ? mgr.TargetDescriptor : null;
            string currentId = current ? current.id : VirtualEnvironmentDescriptor.PassthroughId;
            bool inVirtualEnv = current && !current.isPassthrough;
            bool inFixedVenue = inVirtualEnv &&
                (VirtualEnvironmentManager.IsFixedVenueDescriptor(current) ||
                 (FixedVenueAdapter.Current != null && current == mgr.ActiveDescriptor));
            if (fireworks)
            {
                bool lake = !showingOptional && mgr && mgr.SupportsLakeFireworks;
                fireworks.gameObject.SetActive(lake);
                bool compactLeft = (lake && currentPanelSize.x < 820f) ||
                    (inFixedVenue && !FixedVenueAdapter.IsSeated && currentPanelSize.x < 860f);
                Box((RectTransform)optionalButton.transform, PadX + 106f, HeaderBtnY, compactLeft ? 94f : 120f, HeaderBtnH);
                Box((RectTransform)fireworks.transform, PadX + (compactLeft ? 206f : 236f), HeaderBtnY,
                    compactLeft ? 52f : 80f, HeaderBtnH);
                SetPillSelected(fireworks, lake && mgr.LakeFireworks);
            }

            for (int i = 0; i < cardSlots.Count; i++)
            {
                var slot = cardSlots[i];
                if (showingOptional && slot.Progress)
                {
                    var status = mgr.Status(mgr.Catalog.FindById(slot.EnvId));
                    int percent = mgr.TransferPercent(slot.EnvId);
                    slot.Progress.enabled = status == SceneAvailability.Transferring;
                    Box(slot.Progress.rectTransform, 10f, 68f, (slot.Width - 20f) * percent / 100f, 4f);
                    slot.Subtitle.text = status switch
                    {
                        SceneAvailability.Transferring => $"正在导入 · {percent}%",
                        SceneAvailability.Invalid => "包不匹配 · 请重新导入",
                        _ => "未下载 · 从电脑导入"
                    };
                }
                bool selected = string.Equals(slot.EnvId, currentId, StringComparison.OrdinalIgnoreCase);
                if (slot.SelectedRing) slot.SelectedRing.enabled = selected;
                TintCard(slot);
            }

            LayoutHeaderActions(inVirtualEnv, inFixedVenue);
            if (sceneryButton)
            {
                bool show = !showingOptional && UIController.GetInstance()?.CanHidePanels == true;
                bool replaceTitle = show && currentPanelSize.x < 900f;
                heading.gameObject.SetActive(!replaceTitle);
                sceneryButton.gameObject.SetActive(show);
                float x = replaceTitle ? 0f : fireworks.gameObject.activeSelf ? 326f : 236f;
                Box((RectTransform)sceneryButton.transform, PadX + x, HeaderBtnY, 96f, HeaderBtnH);
            }
            if (codeRainButton) SetPillSelected(codeRainButton, mgr && mgr.CodeRainEnabled);

            bool showVenueUnlock = !showingOptional && inFixedVenue && FixedVenueAdapter.IsInFixedVenue;
            bool available = !showingOptional && mgr && mgr.CanRoam;
            if (!available) roaming = false;
            if (showVenueUnlock)
            {
                bool unlocked = FixedVenueAdapter.IsFreeScreenUnlocked;
                var lbl = venueFreeScreenButton.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.text = unlocked ? "回到银幕" : "解锁自由屏";
                SetPillSelected(venueFreeScreenButton, unlocked);
            }
            if (footerStatus && filmLinkButton)
            {
                float footerY = -bottomDivider.anchoredPosition.y + 12f;
                float statusX = PadX;
                void Place(Button button, bool visible, float width)
                {
                    button.gameObject.SetActive(visible);
                    if (!visible) return;
                    Box((RectTransform)button.transform, statusX, footerY, width, 36f);
                    statusX += width + 10f;
                }
                var ui = UIController.GetInstance();
                bool media = ui && ui.InMediaView;
                bool showFree = !showingOptional && !roaming && !FixedVenueAdapter.IsSeated &&
                    (!inFixedVenue || FixedVenueAdapter.IsFreeScreenUnlocked) &&
                    (!media || ui.IsPhotoViewing || (player && player.Projection == MyVulkanSurfacePlugin.VideoProjection.Flat));
                bool showWindowPassthrough = !showingOptional && !roaming && inVirtualEnv;
                bool compact = (showFree && showVenueUnlock && currentPanelSize.x < 880f) ||
                    (showWindowPassthrough && currentPanelSize.x < 940f);
                bool showEffects = !roaming;
                showEffects &= !showingOptional;
                Place(filmLinkButton, showEffects, compact ? 122f : 152f);
                Place(codeRainButton, showEffects, compact ? 76f : 98f);
                Place(venueFreeScreenButton, showVenueUnlock && !roaming, compact ? 100f : 130f);
                Place(occlusionButton, showFree, compact ? 104f : 114f);
                Place(windowPassthroughToggleButton, showWindowPassthrough, compact ? 96f : 108f);
                Place(windowPassthroughRedrawButton, showWindowPassthrough, compact ? 74f : 84f);
                Place(roamButton, available && !roaming, compact ? 66f : 82f);
                if (showFree)
                {
                    bool occlude = EnvironmentScreenHole.OcclusionEnabled;
                    SetPillSelected(occlusionButton, occlude);
                    occlusionButton.GetComponentInChildren<TMP_Text>(true).text = occlude ? "真实遮挡 · 开" : "真实遮挡 · 关";
                }
                if (showWindowPassthrough)
                {
                    bool wpEnabled = WindowPassthroughController.IsUserEnabled;
                    SetPillSelected(windowPassthroughToggleButton, wpEnabled);
                    if (windowPassthroughToggleButton)
                        windowPassthroughToggleButton.GetComponentInChildren<TMP_Text>(true).text = wpEnabled ? "透视窗 · 开" : "透视窗 · 关";
                    if (windowPassthroughRedrawButton)
                        windowPassthroughRedrawButton.GetComponentInChildren<TMP_Text>(true).text = WindowPassthroughController.IsRedrawing ? "框选中…" : "重绘窗";
                }
                float pitch = (currentPanelSize.x - PadX * 2f + 8f) / steps.Length;
                for (int i = 0; i < steps.Length; i++)
                {
                    steps[i].gameObject.SetActive(roaming);
                    if (roaming) Box((RectTransform)steps[i].transform, PadX + i * pitch, footerY, pitch - 8f, 36f);
                }
                float statusW = currentPanelSize.x - PadX - statusX;
                footerStatus.gameObject.SetActive(!roaming && statusW >= 160f);
                Box(footerStatus.rectTransform, statusX, footerY, statusW, 36f);
            }

            if (filmLinkButton)
            {
                bool supportsFilm = inVirtualEnv && current.supportsFilmLink;
                filmLinkButton.interactable = supportsFilm;
                SetPillSelected(filmLinkButton, supportsFilm && mgr && mgr.FilmLinkEnabled);
            }

            if (footerStatus)
            {
                if (showingOptional) return;
                if (showingOptional)
                    footerStatus.text = "USB 连接电脑，在「头显 → 场景管理」导入";
                else if (!inVirtualEnv)
                {
                    footerStatus.text = "实景透视 · 实时摄像头毛玻璃";
                }
                else
                {
                    bool followReverb = SpatialAudioBridge.FollowSceneReverb;
                    string reverbPart = current.hasReverb && followReverb
                        ? $"混响：{current.reverbName}"
                        : "360° 虚拟环境毛玻璃";
                    if (mgr && mgr.IsTransitioning)
                        footerStatus.text = "正在切换空间…";
                    else if (inFixedVenue)
                    {
                        string modeLabel = FixedVenueAdapter.IsFreeScreenUnlocked
                            ? "自由屏已解锁"
                            : FixedVenueAdapter.CurrentVenueCurveRadius > 0f ? "固定弧幕" : "固定银幕";
                        footerStatus.text = modeLabel + " · " + reverbPart;
                    }
                    else
                        footerStatus.text = reverbPart;
                }
            }
        }

        void OnDestroy()
        {
            if (manager) manager.CatalogChanged -= OnCatalogChanged;
            VirtualEnvironmentManager.EnvironmentChanged -= OnEnvironmentStateChanged;
            VirtualEnvironmentManager.FilmLinkChanged -= OnFilmLinkStateChanged;
            FixedVenueAdapter.SeatChanged -= OnSeatStateChanged;
            WindowPassthroughController.StateChanged -= OnWindowPassthroughStateChanged;
            host?.Dispose();
            host = null;
        }
    }
}
