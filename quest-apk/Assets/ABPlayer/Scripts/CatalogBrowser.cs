using System;
using System.Collections;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;
#if ABPLAYER_PICO
using BrowserSurfaceLayer = ABPlayer.PicoExternalSurfaceLayer;
#else
using BrowserSurfaceLayer = OVROverlay;
#endif

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        internal const int BrowserSurfaceWidth = 3200;
        internal const int BrowserSurfaceHeight = 1800;
        const float BrowserExpandedWidth = 1792f;
        // Between SharedOVROverlayCanvas mainCanvas (-2) and FloatingOverlayHost/DetailDrawer (-5) / Cursor (-10).
        const int BrowserOverlayCompositionDepth = -4;

        AndroidJavaObject browser;
        Coroutine browserPoll;
        GameObject browserOverlayHost;
        BrowserSurfaceLayer browserOverlay;
        BrowserSurfaceOverlaySync browserOverlaySync;
        bool browserSurfaceBound;
        bool browserHwAccelerated;
#if UNITY_ANDROID && !UNITY_EDITOR
        bool browserSurfaceOpened;
#endif
        bool browserHtml5Fullscreen;
        bool browserNavigating;
        bool browserShowingWelcome;
        bool browserCanGoBack;
        bool browserCanGoForward;
        string lastAddress = "";
        string browserCurrentUrl = "";
        string browserCurrentTitle = "";
        bool browserExpanded;
        Transform browserScaledPanel;
        Vector3 browserOriginalScale, browserAppliedScale;
        Func<bool> browserBack;
#if UNITY_EDITOR
        public Action<JObject> BrowserPreviewState;
#endif
        public bool BrowserOpen { get; private set; }
        internal bool IsBrowserSurfaceBound => browserSurfaceBound;
        internal bool IsBrowserHwAccelerated => browserHwAccelerated;
        internal string BrowserCurrentUrl => browserCurrentUrl;
        internal BrowserSurfaceLayer BrowserOverlay => browserOverlay;
        internal Action<string> BrowserNavigateAction;

        internal enum BrowserTouchAction { Down = 0, Move = 1, Up = 2, Cancel = 3 }

        internal sealed class BrowserPointerSurface : MonoBehaviour,
            IPointerDownHandler, IDragHandler, IPointerUpHandler, IPointerExitHandler, IPointerMoveHandler, IScrollHandler
        {
            internal Action<BrowserTouchAction, PointerEventData> Touch;
            internal Action<PointerEventData> Hover;
            internal Action<float> Scroll;
            int? pointer;
            int lastHoverFrame = -1;

            public void OnPointerDown(PointerEventData e)
            {
                if (pointer.HasValue) return;
                pointer = e.pointerId;
                Touch?.Invoke(BrowserTouchAction.Down, e);
            }

            public void OnDrag(PointerEventData e)
            {
                if (pointer == e.pointerId) Touch?.Invoke(BrowserTouchAction.Move, e);
            }

            public void OnPointerUp(PointerEventData e)
            {
                if (pointer != e.pointerId) return;
#if ABPLAYER_PICO
                if (PicoControllerRay.IsCancelling(e.pointerId)) { Cancel(); return; }
#endif
                pointer = null;
                Touch?.Invoke(BrowserTouchAction.Up, e);
            }

            public void OnPointerMove(PointerEventData e)
            {
                if (pointer.HasValue) return;
                if (lastHoverFrame == Time.frameCount) return;
                lastHoverFrame = Time.frameCount;
                Hover?.Invoke(e);
            }

            public void OnPointerExit(PointerEventData e)
            {
                if (pointer == e.pointerId) Cancel();
            }

            void OnDisable() => Cancel();
            void OnApplicationFocus(bool focused) { if (!focused) Cancel(); }
            void OnApplicationPause(bool paused) { if (paused) Cancel(); }

            internal void Cancel()
            {
                if (!pointer.HasValue) return;
                pointer = null;
                Touch?.Invoke(BrowserTouchAction.Cancel, null);
            }

            public void OnScroll(PointerEventData e) => Scroll?.Invoke(e.scrollDelta.y);
        }

        [DefaultExecutionOrder(115)]
        internal sealed class BrowserSurfaceOverlaySync : MonoBehaviour
        {
            internal RectTransform Viewport;
            internal BrowserSurfaceLayer Overlay;
            internal CanvasGroup PanelGroup;
            internal Func<bool> IsSurfaceBound;
            internal Func<bool> ShouldShowPage;
            readonly Vector3[] corners = new Vector3[4];

            internal void SyncNow()
            {
                if (!Overlay || !Viewport) return;
                bool activeInTree = Viewport.gameObject.activeInHierarchy;
                if (!activeInTree)
                {
                    Overlay.colorScale = Vector4.zero;
                    Overlay.hidden = true;
                    return;
                }

                Viewport.GetWorldCorners(corners);
                Vector3 center = (corners[0] + corners[2]) * 0.5f;
                float worldW = Vector3.Distance(corners[3], corners[0]);
                float worldH = Vector3.Distance(corners[1], corners[0]);
                if (worldW > 0.001f && worldH > 0.001f)
                {
                    Overlay.transform.SetPositionAndRotation(center, Viewport.rotation);
                    Overlay.transform.localScale = new Vector3(worldW, worldH, 1f);
                }

                bool xrActive = SharedOVROverlayCanvas.XrActive;
                bool bound = IsSurfaceBound != null && IsSurfaceBound();
                bool surfaceReady = bound && Overlay.externalSurfaceObject != IntPtr.Zero;
                if (!surfaceReady)
                {
                    // Keep OVROverlay unhidden while invisible (colorScale=0) so OVRPlugin allocates
                    // the Android Surface swapchain on frame 1 (matches MyVulkanSurfacePlugin).
                    Overlay.colorScale = Vector4.zero;
                    Overlay.hidden = !xrActive;
                    return;
                }

                bool panelOpaque = !PanelGroup || PanelGroup.alpha >= 0.98f;
                bool inFront = IsViewerInFront(Overlay.transform);
                bool show = xrActive && inFront && panelOpaque && ShouldShowPage != null && ShouldShowPage();
                Overlay.hidden = !show;
                Overlay.colorScale = show ? Vector4.one : Vector4.zero;
            }

            void LateUpdate() => SyncNow();

            static bool IsViewerInFront(Transform quad)
            {
                var cam = OVRManager.FindMainCamera();
                if (!cam || !quad) return true;
                return Vector3.Dot(cam.transform.position - quad.position, quad.forward) <= -0.04f;
            }
        }

        internal static bool MapBrowserPointer(RectTransform rt, ref BrowserTouchAction action, PointerEventData eventData, out float u, out float androidNormY)
        {
            u = androidNormY = 0f;
            if (action != BrowserTouchAction.Cancel)
            {
                if (TryMapBrowserNorm(rt, eventData, out u, out androidNormY)) return true;
                if (action == BrowserTouchAction.Up || action == BrowserTouchAction.Move) action = BrowserTouchAction.Cancel;
                else return false;
            }
            return true;
        }

        static bool TryMapBrowserNorm(RectTransform rt, PointerEventData eventData, out float u, out float androidNormY)
        {
            u = androidNormY = 0f;
            if (!rt || eventData == null || rt.rect.width <= 1f || rt.rect.height <= 1f) return false;
            var cam = eventData.pressEventCamera ? eventData.pressEventCamera : eventData.enterEventCamera;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, eventData.position, cam, out Vector2 localPt) ||
                !rt.rect.Contains(localPt))
                return false;
            u = Mathf.Clamp01((localPt.x - rt.rect.xMin) / rt.rect.width);
            androidNormY = Mathf.Clamp01(1f - (localPt.y - rt.rect.yMin) / rt.rect.height);
            return true;
        }

        internal void ScrollBrowserThumbstick(float stickY)
        {
            if (!BrowserOpen || browserShowingWelcome || browser == null) return;
            float wheel = -ScrollViewJoystickController.ScrollDelta(stickY, 16f);
            if (wheel == 0f) return;
            try { browser.Call("wheel", wheel); }
            catch (AndroidJavaException) {}
        }

        void SetBrowserExpanded(bool expanded)
        {
            if (browserExpanded == expanded) return;
            browserExpanded = expanded;
            if (!expanded)
            {
                // Keep a resize or recenter the viewer made while watching.
                if (browserScaledPanel && browserScaledPanel.localScale == browserAppliedScale)
                    browserScaledPanel.localScale = browserOriginalScale;
                browserScaledPanel = null;
                return;
            }
            if (FixedVenueAdapter.IsSeated || Interaction.CommonData.IsPanelGrabActive) return;
            var rig = Interaction.CommonData.GetPositionController();
            if (!rig || !rig.UIParent || !rig.CenterEye) return;
            var parent = rig.UIParent;
            float distance = Vector3.Distance(rig.CenterEye.position, parent.position);
            // Enlarge smaller floating panels to a 64° horizontal web view, without shrinking a larger screen.
            float width = main.TransformVector(Vector3.right * BrowserExpandedWidth).magnitude;
            if (width < .001f) return;
            float scale = Mathf.Min(Interaction.ScreenSpatialLimits.MaxScaleForDistance(distance),
                parent.localScale.x * (2f * distance * Mathf.Tan(32f * Mathf.Deg2Rad)) / width);
            if (scale <= parent.localScale.x) return;
            browserScaledPanel = parent;
            browserOriginalScale = parent.localScale;
            browserAppliedScale = parent.localScale * (scale / parent.localScale.x);
            parent.localScale = browserAppliedScale;
        }

        void CloseBrowser(bool refreshRail = true)
        {
            if (!BrowserOpen) return;
            SetBrowserExpanded(false);
            browserBack = null;
#if UNITY_EDITOR
            BrowserPreviewState = null;
#endif
            BrowserOpen = false;
            browserHtml5Fullscreen = false;
            browserNavigating = false;
            browserShowingWelcome = false;
            browserCanGoBack = false;
            browserCanGoForward = false;
            browserCurrentUrl = "";
            browserCurrentTitle = "";

            if (browserPoll != null) { StopCoroutine(browserPoll); browserPoll = null; }

            // Teardown order matters: synchronously detach VirtualDisplay/WebView from the Android Surface
            // BEFORE destroying the OVROverlay swapchain.
            if (browser != null)
            {
                try { browser.Call("close"); }
                catch (AndroidJavaException) { Debug.LogWarning("关闭硬件 WebView 失败"); }
                finally { browser.Dispose(); browser = null; }
            }

            if (browserOverlay)
            {
                browserOverlay.externalSurfaceObjectCreated -= OnBrowserSurfaceCreated;
                browserOverlay.hidden = true;
                browserOverlay.enabled = false;
                browserOverlay = null;
            }
            if (browserOverlayHost)
            {
                browserOverlayHost.SetActive(false);
                Destroy(browserOverlayHost);
                browserOverlayHost = null;
            }
            browserOverlaySync = null;
            browserSurfaceBound = false;
            browserHwAccelerated = false;
            BrowserNavigateAction = null;
#if UNITY_ANDROID && !UNITY_EDITOR
            browserSurfaceOpened = false;
#endif

            if (refreshRail) RefreshBrowserChrome();
        }

        void RefreshBrowserChrome()
        {
            rail?.Refresh();
            var ui = UIController.GetInstance();
            if (ui) ui.ShowChrome(ui.ChromeVisible, 0f);
        }

        void OnBrowserSurfaceCreated()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!BrowserOpen || browser == null || !browserOverlay || browserOverlay.externalSurfaceObject == IntPtr.Zero) return;
            try
            {
                using var surface = new AndroidJavaObject(browserOverlay.externalSurfaceObject);
                if (!browserSurfaceOpened)
                {
                    browser.Call("open", surface, BrowserSurfaceWidth, BrowserSurfaceHeight);
                    browserSurfaceOpened = true;
                }
                else
                {
                    browser.Call("attachSurface", surface, BrowserSurfaceWidth, BrowserSurfaceHeight);
                }
                browserSurfaceBound = true;
                browserOverlaySync?.SyncNow();
            }
            catch (AndroidJavaException ex)
            {
                Debug.LogWarning("[ABPlayerBrowser] 绑定硬件 Surface 失败: " + ex.Message);
            }
#endif
        }

        void LaunchBilibiliFromBrowser(string biliUrl, string biliTitle, string biliId, int biliPage)
        {
            if (string.IsNullOrWhiteSpace(biliUrl) ||
                !Uri.TryCreate(biliUrl, UriKind.Absolute, out var parsed) ||
                (parsed.Scheme != "http" && parsed.Scheme != "https") ||
                (!parsed.Host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase) &&
                 !parsed.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)))
                return;

            var media = new CatalogMedia
            {
                Source = "bilibili",
                Uri = biliUrl,
                Title = string.IsNullOrWhiteSpace(biliTitle) ? biliId : biliTitle,
                Author = "B站"
            };
            ClosePopup();
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(
                media,
                Repository?.Find(media),
                part: biliPage > 1 ? biliPage : -1,
                playlist: new[] { media });
        }

        enum BrowserDrawer { None, Bookmarks, Videos }

        void OpenBrowser()
        {
            float panelW = Style.panel.x;
            var panel = Popup("网页浏览器", Style.panel.y);
            Stretch(panel);
            panel.GetComponent<Image>().color = new Color(.44f, .52f, .64f);
            var toolbar = Rect(panel, "BrowserToolbar");
            Box(toolbar, 0, 0, panelW, 76);
            var close = (RectTransform)panel.Find("关闭");
            close.SetParent(toolbar, false);
            Box(close, panelW - 122, 14, 92, 54);

            BrowserOpen = true;
            browserSurfaceBound = false;
            browserHwAccelerated = false;
#if UNITY_ANDROID && !UNITY_EDITOR
            browserSurfaceOpened = false;
#endif
            browserHtml5Fullscreen = false;
            browserNavigating = false;
            browserShowingWelcome = true;
            browserCanGoBack = false;
            browserCanGoForward = false;
            browserCurrentUrl = "";
            browserCurrentTitle = "";
            RefreshBrowserChrome();

            var customBookmarks = BrowserBookmarkRules.DeserializeCustom(PlayerPrefs.GetString(BrowserBookmarkRules.PrefsKey, ""));
            void SaveCustomBookmarks()
            {
                PlayerPrefs.SetString(BrowserBookmarkRules.PrefsKey, BrowserBookmarkRules.SerializeCustom(customBookmarks));
                PlayerPrefs.Save();
            }

            BrowserDrawer drawer = BrowserDrawer.None;
            bool manualFullscreen = false, homeOverPage = false;
            int bookmarkPage = 0, videoPage = 0;
            string activeBiliId = "", activeBiliUrl = "", activeBiliTitle = "";
            int activeBiliPage = 1;
            JArray videos = new();
            const float vpX = 24f, vpY = 76f, vpW = 1440f, vpH = 936f;
            const float right = vpX + vpW + 18f;
            float sidebar = panelW - right - vpX;
            var viewport = Rect(panel, "WebViewport");
            var plate = Surface(viewport, new Color(0.06f, 0.07f, 0.10f, 1f), false);
            plate.sprite = null;
            var status = PanelText(panel, "BrowserStatus", "", Style.labelSize, Style.muted);
            Box(status.rectTransform, 36, 1018, 1232, 50);
            var edit = Input(panel, "", "网页输入", Style, null);
            var address = Input(toolbar, "", "网址、BV 号或搜索关键词", Style, null);
            var hitLayer = Rect(viewport, "WebHitPlate");
            Stretch(hitLayer);
            HitPlate(hitLayer);
            var pointer = hitLayer.gameObject.AddComponent<BrowserPointerSurface>();
            var welcomeRoot = Rect(viewport, "WelcomeRoot");
            Stretch(welcomeRoot);
            var back = At(toolbar, "后退", null, 30, 14, 84, 54);
            var forward = At(toolbar, "前进", null, 124, 14, 84, 54);
            var reloadBtn = At(toolbar, "刷新", () => browser?.Call("history", 0), 218, 14, 84, 54);
            var homeBtn = At(toolbar, "主页", null, 312, 14, 84, 54);
            address.name = "BrowserAddress";
            address.characterLimit = 8192;
            address.textComponent.maskable = true;
            address.textComponent.RecalculateClipping();
            address.GetComponentInChildren<Button>(true).gameObject.SetActive(false);
            Box((RectTransform)address.transform, 410, 12, 710, 58);
            var openBtn = At(toolbar, "打开", null, 1130, 14, 86, 54, true);
            var favBtn = At(toolbar, "收藏", null, 1226, 14, 102, 54);
            favBtn.name = "BrowserBookmarkToggle";
            var favLabel = favBtn.GetComponentInChildren<TMP_Text>(true);
            var tabBookmarksBtn = At(toolbar, "常用书签", null, 1338, 14, 138, 54);
            var tabVideosBtn = At(toolbar, "网页视频", null, 1486, 14, 158, 54);
            var tabVideosLabel = tabVideosBtn.GetComponentInChildren<TMP_Text>(true);
            var fullscreen = At(toolbar, "网页全屏", null, 1654, 14, 134, 54);
            var exitFsBtn = At(panel, "退出全屏", null, panelW / 2 - 88, 1018, 176, 52, true);
            var scrollUpBtn = At(panel, "向上翻页", () => browser?.Call("scroll", -750), 1590, 1018, 144, 50);
            var scrollDownBtn = At(panel, "向下翻页", () => browser?.Call("scroll", 750), 1746, 1018, 144, 50);
            var biliPlayBtn = At(panel, "B站大屏播放",
                () => LaunchBilibiliFromBrowser(activeBiliUrl, activeBiliTitle, activeBiliId, activeBiliPage),
                1360, 1018, 206, 50, true);
            biliPlayBtn.name = "BiliBigScreenPlay";
            var resume = At(welcomeRoot, "继续浏览", null, 0, 0, 460, 60);
            var resumeLabel = resume.GetComponentInChildren<TMP_Text>(true);
            var side = Rect(panel, "BrowserSidebar");
            Box(side, right, vpY, sidebar, vpH);
            var hint = PanelText(side, "VideoHint", "", Style.labelSize, Style.muted);
            hint.textWrappingMode = TextWrappingModes.Normal;
            Box(hint.rectTransform, 14, 12, sidebar - 28, 154);
            var choices = Rect(side, "WebVideos");
            Box(choices, 0, 8, sidebar, vpH - 72);
            var prev = At(side, "上一页", null, 0, vpH - 54, sidebar * .48f, 52);
            var next = At(side, "下一页", null, sidebar * .52f, vpH - 54, sidebar * .48f, 52);
            var grid = Rect(welcomeRoot, "Sites");
            const float gridTotalW = 1280f;
            var welcomeTitle = PanelText(grid, "WelcomeTitle", "常用网站", Style.headingSize, Style.ink);
            Box(welcomeTitle.rectTransform, 0, 0, gridTotalW, 60);
            var homeHint = PanelText(grid, "Tip", "用摇杆或拖动翻页，按返回键回到上一页", Style.labelSize, Style.muted, true);
            Box(homeHint.rectTransform, 0, 640, gridTotalW, 44);
            browserBack = GoBack;
            back.onClick.AddListener(() => GoBack());
            forward.onClick.AddListener(() =>
            {
                if (Nav().ForwardAction == BrowserForwardAction.ResumeAndWebForward) ResumeWebPage();
                browser?.Call("history", 1);
            });
            homeBtn.onClick.AddListener(() => ShowWelcomeHome(explicitHome: true));
            address.onSubmit.AddListener(NavigateTo);
            openBtn.onClick.AddListener(() => NavigateTo(address.text));
            tabBookmarksBtn.onClick.AddListener(() => ToggleDrawer(BrowserDrawer.Bookmarks));
            tabVideosBtn.onClick.AddListener(() => ToggleDrawer(BrowserDrawer.Videos));
            fullscreen.onClick.AddListener(() =>
            {
                manualFullscreen = true;
                ApplyBrowserModeState();
            });
            exitFsBtn.onClick.AddListener(() => ExitFullscreen(all: true));
            resume.onClick.AddListener(() =>
            {
                if (HasLoadedBrowserPage()) ResumeWebPage();
                else NavigateTo(lastAddress);
            });

            bool HasLoadedBrowserPage() => browserNavigating || !string.IsNullOrEmpty(browserCurrentUrl);
            BrowserNavControlState Nav() => BrowserBookmarkRules.ResolveNavControls(
                browserShowingWelcome, HasLoadedBrowserPage() && (!browserShowingWelcome || homeOverPage),
                browserCanGoBack, browserCanGoForward);

            void ExitFullscreen(bool all)
            {
                if (all || !browserHtml5Fullscreen) manualFullscreen = false;
                if (browserHtml5Fullscreen)
                {
                    try { browser?.Call("exitFullscreen"); return; }
                    catch (AndroidJavaException)
                    {
                        browserHtml5Fullscreen = false;
                        status.text = "网站全屏退出失败，请刷新网页";
                    }
                }
                ApplyBrowserModeState();
            }

            bool GoBack()
            {
                if (edit.gameObject.activeSelf || address.isFocused)
                {
                    var field = edit.gameObject.activeSelf ? edit : address;
                    field.DeactivateInputField(clearSelection: true);
                    if (field == address) address.SetTextWithoutNotify(browserShowingWelcome ? "" : browserCurrentUrl);
                    return true;
                }
                if (browserHtml5Fullscreen || manualFullscreen)
                {
                    ExitFullscreen(all: false);
                    return true;
                }
                if (drawer != BrowserDrawer.None) drawer = BrowserDrawer.None;
                else
                {
                    switch (Nav().BackAction)
                    {
                        case BrowserBackAction.ResumePage: ResumeWebPage(); return true;
                        case BrowserBackAction.WebBack: browser?.Call("history", -1); return true;
                        case BrowserBackAction.ShowHome: ShowWelcomeHome(); return true;
                        default: return false;
                    }
                }
                ApplyBrowserModeState();
                return true;
            }

            void ToggleDrawer(BrowserDrawer target)
            {
                drawer = drawer == target ? BrowserDrawer.None : target;
                ApplyBrowserModeState();
            }

            void SetAvailable(Button button, bool available)
            {
                button.interactable = available;
                button.GetComponentInChildren<TMP_Text>(true).alpha = available ? 1f : .46f;
            }

            void ApplyBrowserModeState(bool rebuildList = true)
            {
                var nav = Nav();
                bool expanded = !browserShowingWelcome && (manualFullscreen || browserHtml5Fullscreen);
                bool showDrawer = !expanded && drawer != BrowserDrawer.None;
                bool showPageControls = !expanded && !browserShowingWelcome;
                if (expanded != browserExpanded || showDrawer != side.gameObject.activeSelf) pointer.Cancel();
                SetBrowserExpanded(expanded);
                toolbar.gameObject.SetActive(!expanded);
                side.gameObject.SetActive(showDrawer);
                welcomeRoot.gameObject.SetActive(browserShowingWelcome);
                hitLayer.gameObject.SetActive(nav.WebInputEnabled);
                float width = expanded ? BrowserExpandedWidth : showDrawer ? vpW : browserShowingWelcome ? panelW - 2 * vpX : 1664f;
                float height = browserShowingWelcome ? vpH : width * BrowserSurfaceHeight / BrowserSurfaceWidth;
                Box(viewport, showDrawer ? vpX : (panelW - width) / 2, expanded ? 0 : vpY + (vpH - height) / 2, width, height);
                Box(grid, (width - gridTotalW) / 2, 126, gridTotalW, 682);
                Box((RectTransform)resume.transform, (width + gridTotalW) / 2 - 460, 126, 460, 60);
                resume.gameObject.SetActive(HasLoadedBrowserPage() || lastAddress.Length > 0);
                resumeLabel.text = (HasLoadedBrowserPage() ? "返回网页" : "继续浏览") + "  " + BrowserBookmarkRules.HostDisplay(lastAddress);
                tabVideosLabel.text = !browserShowingWelcome && videos.Count > 0 ? $"网页视频 · {videos.Count}" : "网页视频";
                SetPillSelected(homeBtn, browserShowingWelcome && !showDrawer);
                SetPillSelected(tabBookmarksBtn, drawer == BrowserDrawer.Bookmarks);
                SetPillSelected(tabVideosBtn, drawer == BrowserDrawer.Videos);
                SetAvailable(back, nav.BackInteractable || showDrawer);
                SetAvailable(forward, nav.ForwardInteractable);
                SetAvailable(reloadBtn, nav.ReloadInteractable);
                SetAvailable(fullscreen, nav.WebInputEnabled);
                SetAvailable(tabVideosBtn, nav.WebInputEnabled);
                exitFsBtn.gameObject.SetActive(expanded);
                status.gameObject.SetActive(!expanded && !edit.gameObject.activeSelf);
                scrollUpBtn.gameObject.SetActive(showPageControls);
                scrollDownBtn.gameObject.SetActive(showPageControls);
                biliPlayBtn.gameObject.SetActive(showPageControls && nav.ShowBiliHandoff && activeBiliUrl.Length > 0);
                browserOverlaySync?.SyncNow();
                UpdateBookmarkButtonState();
                if (showDrawer && rebuildList) RenderSidebar();
            }

            void ResumeWebPage()
            {
                drawer = BrowserDrawer.None;
                browserShowingWelcome = false;
                address.SetTextWithoutNotify(browserCurrentUrl);
                status.text = browserCurrentTitle;
                browser?.Call("setPageVisible", true);
                ApplyBrowserModeState();
            }

            void ShowWelcomeHome(bool explicitHome = false)
            {
                pointer.Cancel();
                homeOverPage = explicitHome && (!browserShowingWelcome || homeOverPage);
                drawer = BrowserDrawer.None;
                manualFullscreen = false;
                if (!browserShowingWelcome) browser?.Call("setPageVisible", false);
                browserShowingWelcome = true;
                browserHtml5Fullscreen = false;
                address.SetTextWithoutNotify("");
                edit.SetTextWithoutNotify("");
                edit.gameObject.SetActive(false);
                ApplyBrowserModeState();
                status.text = "";
            }

            void NavigateTo(string raw)
            {
                string trimmed = (raw ?? "").Trim();
                if (string.IsNullOrEmpty(trimmed)) return;
#if UNITY_ANDROID && !UNITY_EDITOR
                if (browser == null) return;
#endif
                if (browser != null && !browser.Call<bool>("navigate", trimmed))
                {
                    status.text = "请输入有效的 HTTP 或 HTTPS 网址，或输入关键词搜索";
                    return;
                }
                drawer = BrowserDrawer.None;
                browserNavigating = true;
                browserShowingWelcome = false;
                status.text = "正在载入…";
                address.SetTextWithoutNotify(trimmed);
                videoPage = 0;
                videos.Clear();
                activeBiliUrl = "";
                ApplyBrowserModeState();
            }
            BrowserNavigateAction = NavigateTo;

            pointer.Touch = (action, e) =>
            {
                if (browserShowingWelcome && action != BrowserTouchAction.Cancel) return;
                if (MapBrowserPointer(viewport, ref action, e, out float x, out float y))
                    browser?.Call("touch", (int)action, x, y);
            };
            pointer.Hover = e =>
            {
                if (browserShowingWelcome) return;
                if (TryMapBrowserNorm(viewport, e, out float x, out float y))
                    browser?.Call("hover", x, y);
            };
            pointer.Scroll = delta =>
            {
                if (browserShowingWelcome) return;
                browser?.Call("wheel", delta);
            };

            // 3x3 common video site quick-launch grid (effortless VR pointer picking without typing).
            const int gridCols = 3;
            const float cardW = 408f, cardH = 148f, cardGapX = 28f, cardGapY = 26f;
            var presets = BrowserBookmarkRules.BuiltInPresets;
            for (int i = 0; i < presets.Length; i++)
            {
                var preset = presets[i];
                int col = i % gridCols, row = i / gridCols;
                float cx = col * (cardW + cardGapX);
                float cy = 96 + row * (cardH + cardGapY);
                var cardRect = Rect(grid, "PresetCard_" + preset.Name);
                Box(cardRect, cx, cy, cardW, cardH);
                var cardBtn = SiteButton(cardRect, false);
                cardBtn.name = "Bookmark_" + preset.Name;
                string targetUrl = preset.Url;
                cardBtn.onClick.AddListener(() => NavigateTo(targetUrl));
                var cardTitle = PanelText(cardRect, "Title", preset.Name, Style.headingSize * 0.94f, Style.ink);
                Box(cardTitle.rectTransform, 24, 28, cardW - 48, 44);
                var cardSub = PanelText(cardRect, "Sub", $"{preset.Note}  ·  {BrowserBookmarkRules.HostDisplay(preset.Url)}", Style.smallSize, Style.muted);
                Box(cardSub.rectTransform, 24, 84, cardW - 48, 34);
            }

            Button SiteButton(RectTransform rect, bool selected)
            {
                var normal = new Color(.14f, .17f, .22f);
                var button = AttachButton(rect, RoundedSurface(rect, normal, 16f));
                var hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>();
                hover.normalColor = selected ? new Color(.18f, .30f, .44f) : normal;
                hover.hoverColor = new Color(.24f, .38f, .52f);
                hover.fadeDuration = .1f;
                hover.RefreshVisual();
                return button;
            }

            edit.name = "BrowserField";
            foreach (var b in edit.GetComponentsInChildren<Button>(true)) b.gameObject.SetActive(false);
            Box((RectTransform)edit.transform, 76, 1018, 754, 54);
            edit.onValueChanged.AddListener(s => browser?.Call("text", s, false));
            edit.onSubmit.AddListener(s => browser?.Call("text", s, true));
            edit.onEndEdit.AddListener(_ =>
            {
                edit.SetTextWithoutNotify("");
                edit.gameObject.SetActive(false);
                status.gameObject.SetActive(!browserExpanded);
            });
            edit.gameObject.SetActive(false);

            void UpdateBookmarkButtonState()
            {
                bool hasUrl = !browserShowingWelcome && !browserNavigating && !string.IsNullOrEmpty(browserCurrentUrl) &&
                    BrowserBookmarkRules.TryNormalizeUrl(browserCurrentUrl, out _);
                bool saved = hasUrl && BrowserBookmarkRules.Contains(customBookmarks, browserCurrentUrl);
                if (favLabel) favLabel.text = saved ? "已收藏" : "收藏";
                SetPillSelected(favBtn, saved);
                SetAvailable(favBtn, hasUrl);
            }

            favBtn.onClick.AddListener(() =>
            {
                if (string.IsNullOrEmpty(browserCurrentUrl)) return;
                if (BrowserBookmarkRules.ToggleCustom(customBookmarks, browserCurrentUrl, browserCurrentTitle, out var updated, out bool added))
                {
                    customBookmarks = updated;
                    SaveCustomBookmarks();
                    status.text = added ? "已收藏到「常用书签」" : "已从「常用书签」移除";
                    bookmarkPage = 0;
                    UpdateBookmarkButtonState();
                    if (drawer == BrowserDrawer.Bookmarks) RenderSidebar();
                }
            });

            void RenderSidebar()
            {
                Clear(choices);
                float listH = choices.rect.height;
                if (drawer == BrowserDrawer.Bookmarks)
                {
                    var items = browserShowingWelcome ? customBookmarks : BrowserBookmarkRules.MergeDisplayList(customBookmarks);
                    hint.text = "还没有收藏。打开网页后，点地址栏右侧的「收藏」。";
                    hint.gameObject.SetActive(items.Count == 0);
                    const float rowH = 94f;
                    int perPage = Mathf.Max(1, Mathf.FloorToInt(listH / rowH));
                    bookmarkPage = Mathf.Clamp(bookmarkPage, 0, Mathf.Max(0, (items.Count - 1) / perPage));
                    prev.gameObject.SetActive(bookmarkPage > 0);
                    next.gameObject.SetActive((bookmarkPage + 1) * perPage < items.Count);

                    string currentKey = BrowserBookmarkRules.CanonicalCompareKey(browserCurrentUrl);
                    for (int slot = 0; slot < perPage && bookmarkPage * perPage + slot < items.Count; slot++)
                    {
                        var bm = items[bookmarkPage * perPage + slot];
                        float y = slot * rowH;
                        bool removable = !bm.BuiltIn;
                        float btnW = removable ? sidebar - 58f : sidebar;
                        bool activeSite = !browserShowingWelcome && currentKey.Length > 0 &&
                            BrowserBookmarkRules.CanonicalCompareKey(bm.Url) == currentKey;

                        var rowRect = Rect(choices, "SideBm_" + bm.Name);
                        Box(rowRect, 0, y, btnW, 84f);
                        var rowBtn = SiteButton(rowRect, activeSite);
                        rowBtn.name = "SideBookmark_" + bm.Name;
                        string targetUrl = bm.Url;
                        rowBtn.onClick.AddListener(() => NavigateTo(targetUrl));

                        var nameText = PanelText(rowRect, "Name", bm.Name, Style.labelSize, Style.ink);
                        Box(nameText.rectTransform, 16, 2, btnW - 32, 44);
                        string subLabel = removable
                            ? "自选 · " + BrowserBookmarkRules.HostDisplay(bm.Url)
                            : (string.IsNullOrEmpty(bm.Note) ? BrowserBookmarkRules.HostDisplay(bm.Url) : bm.Note);
                        var subText = PanelText(rowRect, "Sub", subLabel, Style.smallSize, Style.muted);
                        Box(subText.rectTransform, 16, 43, btnW - 32, 36);

                        if (removable)
                        {
                            string removeUrl = bm.Url;
                            var del = At(choices, "×", () =>
                            {
                                customBookmarks = BrowserBookmarkRules.RemoveCustom(customBookmarks, removeUrl);
                                SaveCustomBookmarks();
                                UpdateBookmarkButtonState();
                                RenderSidebar();
                            }, sidebar - 50f, y + 16f, 50f, 52f);
                            del.name = "DelBookmark_" + slot;
                        }
                    }
                    return;
                }

                hint.text = activeBiliUrl.Length > 0 ? "请点下方「B站大屏播放」。" : "暂未发现可转到播放器的视频。可以在网页内播放，再点「网页全屏」。";
                hint.gameObject.SetActive(videos.Count == 0);
                int videoPerPage = Mathf.Max(1, Mathf.FloorToInt(listH / 106f));
                videoPage = Mathf.Clamp(videoPage, 0, Mathf.Max(0, (videos.Count - 1) / videoPerPage));
                prev.gameObject.SetActive(videoPage > 0);
                next.gameObject.SetActive((videoPage + 1) * videoPerPage < videos.Count);
                for (int slot = 0; slot < videoPerPage && videoPage * videoPerPage + slot < videos.Count; slot++)
                {
                    var v = videos[videoPage * videoPerPage + slot];
                    int id = (int)v["id"];
                    float y = slot * 106f;
                    var b = At(choices, "大屏播放 " + v["type"], () => browser?.Call("play", id), 0, y, sidebar, 54, activeBiliUrl.Length == 0 && slot == 0);
                    b.name = "WebVideo" + id;
                    var label = PanelText(choices, "File", $"{v["host"]} / {v["name"]}", Style.smallSize, Style.muted);
                    label.richText = false;
                    Box(label.rectTransform, 4, y + 54f, sidebar - 8, 40);
                }
            }
            prev.onClick.AddListener(() =>
            {
                if (drawer == BrowserDrawer.Videos) videoPage--; else bookmarkPage--;
                RenderSidebar();
            });
            next.onClick.AddListener(() =>
            {
                if (drawer == BrowserDrawer.Videos) videoPage++; else bookmarkPage++;
                RenderSidebar();
            });
            ApplyBrowserModeState();

            void ApplySnapshot(JObject snapshot)
            {
                string url = (string)snapshot["url"] ?? "";
                bool changedPage = url != browserCurrentUrl;
                bool wasFullscreen = browserHtml5Fullscreen, wasNavigating = browserNavigating;
                bool couldGoBack = browserCanGoBack, couldGoForward = browserCanGoForward;
                string previousBili = activeBiliUrl;
                browserHwAccelerated = (bool?)snapshot["hwAccelerated"] == true;
                browserCanGoBack = (bool?)snapshot["back"] == true;
                browserCanGoForward = (bool?)snapshot["forward"] == true;
                browserHtml5Fullscreen = !browserShowingWelcome && (bool?)snapshot["fullscreen"] == true;
                browserCurrentTitle = (string)snapshot["title"] ?? "";
                string msg = (string)snapshot["message"] ?? "";
                if (url.Length > 0)
                {
                    if (changedPage) videoPage = 0;
                    if (!browserShowingWelcome && !address.isFocused && (changedPage || browserNavigating))
                        address.SetTextWithoutNotify(url);
                    lastAddress = browserCurrentUrl = url;
                    browserNavigating = false;
                }
                else if (msg.Length > 0)
                {
                    browserNavigating = false;
                    browserCurrentUrl = "";
                    ShowWelcomeHome();
                }
                var bili = snapshot["bilibili"] as JObject;
                activeBiliId = (string)bili?["id"] ?? "";
                activeBiliUrl = (string)bili?["url"] ?? "";
                activeBiliTitle = (string)bili?["title"] ?? activeBiliId;
                activeBiliPage = (int?)bili?["page"] ?? 1;
                if (!browserShowingWelcome)
                {
                    var progress = (int?)snapshot["progress"] ?? 0;
                    string title = activeBiliUrl.Length > 0 ? activeBiliTitle : browserCurrentTitle;
                    if (activeBiliPage > 1) title = $"P{activeBiliPage} · {title}";
                    if (browserNavigating) status.text = "正在载入…";
                    else if ((bool?)snapshot["loading"] == true && progress > 0 && progress < 100)
                        status.text = $"正在载入 {progress}%";
                    else if (msg.Length > 0) status.text = msg;
                    else if ((bool?)snapshot["isolated"] == false)
                        status.text = "大屏播放不携带网页登录信息  ·  " + title;
                    else status.text = title;
                }
                else if (url.Length == 0) status.text = msg;

                var nextVideos = snapshot["videos"] as JArray ?? new JArray();
                bool sourcesChanged = !JToken.DeepEquals(videos, nextVideos);
                videos = nextVideos;
                bool refreshList = changedPage || (drawer == BrowserDrawer.Videos && (sourcesChanged || previousBili != activeBiliUrl));
                if (wasFullscreen != browserHtml5Fullscreen || changedPage || sourcesChanged || previousBili != activeBiliUrl ||
                    wasNavigating != browserNavigating || couldGoBack != browserCanGoBack || couldGoForward != browserCanGoForward)
                    ApplyBrowserModeState(refreshList || wasFullscreen != browserHtml5Fullscreen);
            }

#if UNITY_EDITOR
            BrowserPreviewState = ApplySnapshot;
#elif UNITY_ANDROID
#if ABPLAYER_PICO
            bool browserFlipY = PicoUiOrientation.SurfaceFlipY;
#endif
            try
            {
                browser = new AndroidJavaObject("com.abplayer.xr.WebBrowserBridge");
#if ABPLAYER_PICO
                browser.Call("setPicoBrowserFlipY", browserFlipY);
#endif
                CreateBrowserSurfaceOverlay(viewport);
                browserPoll = StartCoroutine(Poll());
            }
            catch (AndroidJavaException ex)
            {
                status.text = "无法启动硬件 WebView：" + ex.Message;
            }

            IEnumerator Poll()
            {
                var tick = new WaitForSecondsRealtime(0.12f);
                while (BrowserOpen && panel)
                {
#if ABPLAYER_PICO
                    if (browserFlipY != PicoUiOrientation.SurfaceFlipY)
                    {
                        browserFlipY = PicoUiOrientation.SurfaceFlipY;
                        browser.Call("setPicoBrowserFlipY", browserFlipY);
                    }
#endif
                    if (!browserSurfaceBound && browserOverlay && browserOverlay.externalSurfaceObject != IntPtr.Zero)
                        OnBrowserSurfaceCreated();

                    string request = browser.Call<string>("pollLaunch");
                    if (!string.IsNullOrEmpty(request) && !browserShowingWelcome)
                    {
                        var play = ExternalPlaybackBridge.ParseLaunchJson(request);
                        if (play == null || !Uri.TryCreate(play.VideoUrl, UriKind.Absolute, out var u) ||
                            (u.Scheme != "http" && u.Scheme != "https") || u.UserInfo.Length > 0)
                        { status.text = "无效的网页视频地址"; yield return tick; continue; }
                        play.FromBrowser = true;
                        browserPoll = null;
                        ClosePopup();
                        PlayerApp.GetVideoPlayerManager().PlayExternalLaunch(play);
                        yield break;
                    }

                    string state = browser.Call<string>("pollState");
                    if (!string.IsNullOrEmpty(state)) ApplySnapshot(JObject.Parse(state));

                    string focus = browser.Call<string>("pollFocus");
                    if (!string.IsNullOrEmpty(focus) && !browserShowingWelcome)
                    {
                        var input = JObject.Parse(focus);
                        status.gameObject.SetActive(false);
                        edit.gameObject.SetActive(true);
                        edit.contentType = (bool)input["secret"] ? TMP_InputField.ContentType.Password : TMP_InputField.ContentType.Standard;
                        edit.SetTextWithoutNotify((string)input["text"] ?? "");
                        edit.GetComponent<QuestInputFieldKeyboardHelper>()?.FocusAndOpenKeyboard();
                    }

                    yield return tick;
                }
            }
#endif
        }

        void CreateBrowserSurfaceOverlay(RectTransform viewport)
        {
            browserOverlayHost = new GameObject("WebBrowserSurfaceOverlay");
            browserOverlayHost.SetActive(false);

            browserOverlay = browserOverlayHost.AddComponent<BrowserSurfaceLayer>();
            browserOverlay.externalSurfaceWidth = BrowserSurfaceWidth;
            browserOverlay.externalSurfaceHeight = BrowserSurfaceHeight;
            browserOverlay.compositionDepth = BrowserOverlayCompositionDepth;
#if !ABPLAYER_PICO
            browserOverlay.currentOverlayType = OVROverlay.OverlayType.Underlay;
            browserOverlay.currentOverlayShape = OVROverlay.OverlayShape.Quad;
            browserOverlay.isExternalSurface = true;
            browserOverlay.noDepthBufferTesting = true;
            browserOverlay.isDynamic = false;
            browserOverlay.isAlphaPremultiplied = false;
            browserOverlay.useAutomaticFiltering = false;
            browserOverlay.useEfficientSharpen = false;
            browserOverlay.useExpensiveSharpen = false;
            browserOverlay.useExpensiveSuperSample = false;
            browserOverlay.useBicubicFiltering = false;
            browserOverlay.useEfficientSupersample = true;
            browserOverlay.overrideTextureRectMatrix = true;
            browserOverlay.invertTextureRects = false;
            browserOverlay.SetSrcDestRects(
                new Rect(0f, 0f, 1f, 1f), new Rect(0f, 0f, 1f, 1f),
                new Rect(0f, 0f, 1f, 1f), new Rect(0f, 0f, 1f, 1f));
            browserOverlay.overridePerLayerColorScaleAndOffset = true;
#endif
            browserOverlay.colorScale = Vector4.zero;
            browserOverlay.colorOffset = Vector4.zero;
            browserOverlay.hidden = false;
            browserOverlay.externalSurfaceObjectCreated += OnBrowserSurfaceCreated;

            browserOverlaySync = browserOverlayHost.AddComponent<BrowserSurfaceOverlaySync>();
            browserOverlaySync.Viewport = viewport;
            browserOverlaySync.Overlay = browserOverlay;
            browserOverlaySync.PanelGroup = popoverGroup;
            browserOverlaySync.IsSurfaceBound = () => browserSurfaceBound;
            browserOverlaySync.ShouldShowPage = () => BrowserOpen && !browserShowingWelcome && (browserNavigating || !string.IsNullOrEmpty(browserCurrentUrl));
            browserOverlaySync.SyncNow();

            browserOverlayHost.SetActive(true);
            if (browserOverlay.externalSurfaceObject != IntPtr.Zero)
                OnBrowserSurfaceCreated();
        }
    }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    internal static class CatalogBrowserReplayPreset
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Register() => XrReplay.RegisterExternalPreset("web-browser", Run);

        static IEnumerator Run(XrReplay host, CatalogHomeView home, MyVulkanSurfacePlugin player)
        {
            if (host.Eye && host.Placement && host.Placement.panel)
            {
                Vector3 fwd = host.Eye.forward;
                Vector3 up = host.Eye.up;
                host.Placement.panel.SetPositionAndRotation(
                    host.Eye.position + fwd * 1.55f,
                    Quaternion.LookRotation(fwd, up));
            }
            yield return host.RunFrames(4);

            home.Navigate("browser");
            yield return host.RunUntil("browser open", () => home.BrowserOpen, 8f);
            var bar = UIController.GetInstance().TopbarTransform.GetComponent<CanvasGroup>();
            host.Assert(bar.alpha == 0f && !bar.blocksRaycasts && !bar.interactable, "catalog toolbar covers browser");
#if UNITY_ANDROID && !UNITY_EDITOR
            yield return host.RunUntil("hardware surface bound",
                () => home.IsBrowserSurfaceBound && home.BrowserOverlay && home.BrowserOverlay.externalSurfaceObject != IntPtr.Zero, 10f);
#endif
            home.BrowserNavigateAction?.Invoke("https://www.bilibili.com/video/BV1GJ411x7h7");
#if UNITY_ANDROID && !UNITY_EDITOR
            yield return host.RunUntil("bilibili url & handoff ready", () =>
            {
                if (!home.BrowserOpen) return false;
                if (string.IsNullOrEmpty(home.BrowserCurrentUrl) || home.BrowserCurrentUrl.IndexOf("BV1GJ411x7h7", StringComparison.OrdinalIgnoreCase) < 0)
                    return false;
                var btn = host.FindCatalogButton("BiliBigScreenPlay");
                return btn && btn.gameObject.activeInHierarchy;
            }, 20f);
            // Allow the page and HTML5 video to render before checking the external surface.
            float dwellUntil = Time.realtimeSinceStartup + 6f;
            while (Time.realtimeSinceStartup < dwellUntil) yield return null;

            var ovr = home.BrowserOverlay;
            host.Assert(ovr && ovr.externalSurfaceWidth == CatalogHomeView.BrowserSurfaceWidth &&
                ovr.externalSurfaceHeight == CatalogHomeView.BrowserSurfaceHeight, "Unexpected browser surface size");
            Debug.Log($"[ABPlayerBrowserReplay] READY_FOR_SCREENSHOT url={home.BrowserCurrentUrl} hwAccel={home.IsBrowserHwAccelerated} " +
                      $"layerId={(ovr ? ovr.layerId : 0)} hidden={(ovr ? ovr.hidden : true)} colorA={(ovr ? ovr.colorScale.w : 0f):F2} " +
                      $"size={(ovr ? ovr.externalSurfaceWidth : 0)}x{(ovr ? ovr.externalSurfaceHeight : 0)}");
            host.LogStep("browser-bili-loaded", new
            {
                url = home.BrowserCurrentUrl,
                hwAccelerated = home.IsBrowserHwAccelerated,
                layerId = ovr ? ovr.layerId : 0,
                hidden = ovr ? ovr.hidden : true,
                width = ovr ? ovr.externalSurfaceWidth : 0,
                height = ovr ? ovr.externalSurfaceHeight : 0
            });

            // Hold 8s so host script can capture a real Quest compositor screenshot + dumpsys display.
            float holdUntil = Time.realtimeSinceStartup + 8f;
            while (Time.realtimeSinceStartup < holdUntil) yield return null;

            // Exercise thumbstick wheel scrolling on the VirtualDisplay WebView.
            for (int i = 0; i < 12; i++)
            {
                home.ScrollBrowserThumbstick(-0.85f);
                yield return null;
            }
            yield return new WaitForSecondsRealtime(1.5f);

            // Click the pinned Bilibili big-screen playback button and verify clean handoff to BilibiliClient.
            var biliBtn = host.FindCatalogButton("BiliBigScreenPlay");
            host.Assert(biliBtn && biliBtn.gameObject.activeInHierarchy, "BiliBigScreenPlay button missing");
            biliBtn.onClick.Invoke();
            yield return host.RunUntil("browser closed after bili handoff", () => !home.BrowserOpen && !home.BrowserOverlay, 6f);
            var mgr = PlayerApp.GetVideoPlayerManager();
            yield return host.RunUntil("bilibili big-screen playback started", () =>
                mgr && mgr.CurrentPlayingFeed != null && mgr.CurrentPlayingFeed.catalogMedia != null &&
                mgr.CurrentPlayingFeed.catalogMedia.Source == "bilibili" &&
                (player.HasFrame || !string.IsNullOrEmpty(mgr.CurrentPlayingFeed.catalogMedia.Uri)), 18f);
            float playDwell = Time.realtimeSinceStartup + 5f;
            while (Time.realtimeSinceStartup < playDwell && !player.HasFrame) yield return null;
            Debug.Log($"[ABPlayerBrowserReplay] BILIBILI_HANDOFF_OK hasFrame={player.HasFrame} " +
                      $"title={mgr.CurrentPlayingFeed?.title} uri={mgr.CurrentPlayingFeed?.catalogMedia?.Uri}");
            host.LogStep("bilibili-handoff", new
            {
                browserClosed = !home.BrowserOpen,
                hasFrame = player.HasFrame,
                source = mgr.CurrentPlayingFeed?.catalogMedia?.Source,
                uri = mgr.CurrentPlayingFeed?.catalogMedia?.Uri,
                title = mgr.CurrentPlayingFeed?.title
            });
#else
            yield return host.RunFrames(4);
            home.ClosePopup();
            host.Assert(!home.BrowserOpen, "browser failed to close");
            host.Assert(bar.alpha == 1f && bar.blocksRaycasts && bar.interactable, "catalog toolbar missing after browser close");
#endif
        }
    }
#endif
}
