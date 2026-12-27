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
        const int BrowserSurfaceWidth = 1920;
        const int BrowserSurfaceHeight = 1080;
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
        float browserWheelAccum;
        float browserLastWheelSentAt;
        public bool BrowserOpen { get; private set; }
        internal bool IsBrowserSurfaceBound => browserSurfaceBound;
        internal bool IsBrowserHwAccelerated => browserHwAccelerated;
        internal string BrowserCurrentUrl => browserCurrentUrl;
        internal BrowserSurfaceLayer BrowserOverlay => browserOverlay;
        internal Action<string> BrowserNavigateAction;
        internal bool BrowserHtml5Fullscreen => BrowserOpen && browserHtml5Fullscreen;

        internal enum BrowserTouchAction { Down = 0, Move = 1, Up = 2, Cancel = 3 }

        internal sealed class BrowserPointerSurface : MonoBehaviour,
            IPointerDownHandler, IDragHandler, IPointerUpHandler, IPointerExitHandler, IPointerMoveHandler, IScrollHandler
        {
            internal Action<BrowserTouchAction, PointerEventData> Touch;
            internal Action<PointerEventData> Hover;
            internal Action<float> Scroll;
            int? pointer;
            float lastHoverAt;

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
                pointer = null;
                Touch?.Invoke(BrowserTouchAction.Up, e);
            }

            public void OnPointerMove(PointerEventData e)
            {
                if (pointer.HasValue) return;
                float now = Time.unscaledTime;
                if (now - lastHoverAt < 0.016f) return;
                lastHoverAt = now;
                Hover?.Invoke(e);
            }

            public void OnPointerExit(PointerEventData e)
            {
                if (pointer == e.pointerId) Cancel();
            }

            void OnDisable() => Cancel();
            void OnApplicationFocus(bool focused) { if (!focused) Cancel(); }
            void OnApplicationPause(bool paused) { if (paused) Cancel(); }

            void Cancel()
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
            float linear = Mathf.Sign(stickY) * Mathf.InverseLerp(ScrollViewJoystickController.Deadzone, 1f, Mathf.Abs(stickY));
            browserWheelAccum += linear * 16f * Mathf.Min(Time.unscaledDeltaTime, 1f / 30f);
            float now = Time.unscaledTime;
            if (Mathf.Abs(browserWheelAccum) >= 0.25f || now - browserLastWheelSentAt >= 0.033f)
            {
                float send = browserWheelAccum;
                browserWheelAccum = 0f;
                browserLastWheelSentAt = now;
                if (Mathf.Abs(send) >= 0.01f)
                {
                    try { browser.Call("wheel", send); }
                    catch (AndroidJavaException) {}
                }
            }
        }

        internal bool ExitBrowserHtml5Fullscreen()
        {
            if (!BrowserHtml5Fullscreen || browserShowingWelcome || browser == null) return false;
            try { browser.Call("history", -1); }
            catch (AndroidJavaException) {}
            return true;
        }

        void CloseBrowser(bool refreshRail = true)
        {
            if (!BrowserOpen) return;
            BrowserOpen = false;
            browserHtml5Fullscreen = false;
            browserNavigating = false;
            browserShowingWelcome = false;
            browserCanGoBack = false;
            browserCanGoForward = false;
            browserCurrentUrl = "";
            browserCurrentTitle = "";
            browserWheelAccum = 0f;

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

            if (refreshRail) rail?.Refresh();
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

        void OpenBrowser()
        {
            float panelW = Style.panel.x - 36f;
            float panelH = Style.panel.y - 24f;
            var panel = Popup("网页浏览器", panelH);
            Box(panel, 18f, 12f, panelW, panelH);
            var closeChild = panel.Find("关闭") as RectTransform;
            if (closeChild) Box(closeChild, panelW - 138f, 14f, 120f, 52f);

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
            browserWheelAccum = 0f;
            rail.Refresh();

            var customBookmarks = BrowserBookmarkRules.DeserializeCustom(PlayerPrefs.GetString(BrowserBookmarkRules.PrefsKey, ""));
            void SaveCustomBookmarks()
            {
                PlayerPrefs.SetString(BrowserBookmarkRules.PrefsKey, BrowserBookmarkRules.SerializeCustom(customBookmarks));
                PlayerPrefs.Save();
            }

            // Strictly 16:9 viewport (1472 x 828) matching the 1920 x 1080 OVROverlay External Surface.
            const float vpX = 18f, vpY = 80f, vpW = 1472f, vpH = 828f;
            float right = vpX + vpW + 18f;
            float sidebar = panelW - right - 18f;

            TMP_InputField address = null;
            TMP_InputField edit = null;
            TMP_Text status = null;
            RectTransform welcomeRoot = null;
            RectTransform hitLayer = null;
            Button back = null;
            Button forward = null;
            Button reloadBtn = null;
            Button exitFsBtn = null;
            Button scrollUpBtn = null;
            Button scrollDownBtn = null;
            Action refreshSidebar = null;
            Action refreshBookmarkBtn = null;

            bool HasLoadedBrowserPage() => browserNavigating || !string.IsNullOrEmpty(browserCurrentUrl);

            void ApplyBrowserModeState()
            {
                var nav = BrowserBookmarkRules.ResolveNavControls(
                    browserShowingWelcome,
                    HasLoadedBrowserPage(),
                    browserCanGoBack,
                    browserCanGoForward);
                if (welcomeRoot) welcomeRoot.gameObject.SetActive(browserShowingWelcome);
                if (hitLayer) hitLayer.gameObject.SetActive(nav.WebInputEnabled);
                if (back) back.interactable = nav.BackInteractable;
                if (forward) forward.interactable = nav.ForwardInteractable;
                if (reloadBtn) reloadBtn.interactable = nav.ReloadInteractable;
                if (scrollUpBtn) scrollUpBtn.interactable = nav.WebInputEnabled;
                if (scrollDownBtn) scrollDownBtn.interactable = nav.WebInputEnabled;
                if (exitFsBtn) exitFsBtn.gameObject.SetActive(!browserShowingWelcome && browserHtml5Fullscreen);
                browserOverlaySync?.SyncNow();
                refreshBookmarkBtn?.Invoke();
                refreshSidebar?.Invoke();
            }

            void ResumeWebPage()
            {
                bool wasWelcome = browserShowingWelcome;
                browserShowingWelcome = false;
                if (wasWelcome) browser?.Call("setPageVisible", true);
                ApplyBrowserModeState();
            }

            void ShowWelcomeHome()
            {
                browserShowingWelcome = true;
                browserHtml5Fullscreen = false;
                if (edit)
                {
                    edit.SetTextWithoutNotify("");
                    edit.gameObject.SetActive(false);
                }
                browser?.Call("setPageVisible", false);
                ApplyBrowserModeState();
                if (status)
                {
                    status.text = HasLoadedBrowserPage()
                        ? "主页 · 点击「后退」可返回当前网页"
                        : "桌面模式 · 支持内嵌硬解、HLS/DASH 与 B 站转大屏";
                }
            }

            void NavigateTo(string raw)
            {
                string trimmed = (raw ?? "").Trim();
                if (string.IsNullOrEmpty(trimmed)) return;
                bool wasWelcome = browserShowingWelcome;
                browserNavigating = true;
                browserShowingWelcome = false;
                if (wasWelcome) browser?.Call("setPageVisible", true);
                if (address && !address.isFocused) address.SetTextWithoutNotify(trimmed);
                browser?.Call("navigate", trimmed);
                ApplyBrowserModeState();
            }
            BrowserNavigateAction = NavigateTo;

            back = At(panel, "后退", () =>
            {
                var nav = BrowserBookmarkRules.ResolveNavControls(
                    browserShowingWelcome, HasLoadedBrowserPage(), browserCanGoBack, browserCanGoForward);
                if (nav.BackAction == BrowserBackAction.ResumePage) ResumeWebPage();
                else if (nav.BackAction == BrowserBackAction.WebBack) browser?.Call("history", -1);
            }, 18, 14, 92, 52);
            forward = At(panel, "前进", () =>
            {
                var nav = BrowserBookmarkRules.ResolveNavControls(
                    browserShowingWelcome, HasLoadedBrowserPage(), browserCanGoBack, browserCanGoForward);
                if (nav.ForwardAction == BrowserForwardAction.ResumeAndWebForward)
                {
                    ResumeWebPage();
                    browser?.Call("history", 1);
                }
                else if (nav.ForwardAction == BrowserForwardAction.WebForward)
                {
                    browser?.Call("history", 1);
                }
            }, 118, 14, 92, 52);
            reloadBtn = At(panel, "刷新", () =>
            {
                if (!browserShowingWelcome && HasLoadedBrowserPage()) browser?.Call("history", 0);
            }, 218, 14, 92, 52);
            back.interactable = forward.interactable = reloadBtn.interactable = false;

            address = Input(panel, lastAddress, "输入网址、BV 号或搜索关键词", Style, NavigateTo);
            address.name = "BrowserAddress";
            address.characterLimit = 8192;
            Box((RectTransform)address.transform, 322, 12, panelW - 596, 56);
            At(panel, "打开", () => NavigateTo(address.text), panelW - 262, 14, 112, 52, true);

            // Opaque sharp-corner viewport plate ensures SharedOVROverlayCanvas punches dstAlpha=0 cleanly
            // across the exact bounds where BrowserSurfaceOverlay (Underlay -4) renders.
            var viewport = Rect(panel, "WebViewport");
            Box(viewport, vpX, vpY, vpW, vpH);
            Surface(viewport, new Color(0.06f, 0.07f, 0.10f, 1f), false, null);

            hitLayer = Rect(viewport, "WebHitPlate");
            Stretch(hitLayer);
            HitPlate(hitLayer);
            var pointer = hitLayer.gameObject.AddComponent<BrowserPointerSurface>();
            pointer.Touch = (action, e) =>
            {
                if (browserShowingWelcome) return;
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
            hitLayer.gameObject.SetActive(false);

            welcomeRoot = Rect(viewport, "WelcomeRoot");
            Stretch(welcomeRoot);
            var welcomeTitle = PanelText(welcomeRoot, "WelcomeTitle", "网页浏览器 · 硬件 Surface 1080p", Style.headingSize, Style.ink, true);
            Box(welcomeTitle.rectTransform, 80, 52, vpW - 160, 48);
            var welcomeDesc = PanelText(welcomeRoot, "WelcomeDesc",
                "点选下方常用视频网站直达，或输入网址 / B 站 BV 号 / 关键词；B 站视频页可在右侧一键转调大屏播放",
                Style.smallSize, Style.muted, true);
            Box(welcomeDesc.rectTransform, 80, 108, vpW - 160, 36);

            // 3x3 common video site quick-launch grid (effortless VR pointer picking without typing).
            const int gridCols = 3;
            const float cardW = 408f, cardH = 148f, cardGapX = 28f, cardGapY = 26f;
            float gridTotalW = gridCols * cardW + (gridCols - 1) * cardGapX;
            float gridStartX = (vpW - gridTotalW) * 0.5f;
            const float gridStartY = 192f;
            var presets = BrowserBookmarkRules.BuiltInPresets;
            for (int i = 0; i < presets.Length; i++)
            {
                var preset = presets[i];
                int col = i % gridCols, row = i / gridCols;
                float cx = gridStartX + col * (cardW + cardGapX);
                float cy = gridStartY + row * (cardH + cardGapY);
                var cardRect = Rect(welcomeRoot, "PresetCard_" + preset.Name);
                Box(cardRect, cx, cy, cardW, cardH);
                var cardBg = RoundedSurface(cardRect, i == 0 ? new Color(0.14f, 0.25f, 0.38f, 0.94f) : new Color(0.14f, 0.16f, 0.21f, 0.92f), 16f, true);
                var cardBtn = AttachButton(cardRect, cardBg);
                cardBtn.name = "Bookmark_" + preset.Name;
                string targetUrl = preset.Url;
                cardBtn.onClick.AddListener(() => NavigateTo(targetUrl));
                var cardTitle = PanelText(cardRect, "Title", preset.Name, Style.headingSize * 0.94f, Style.ink);
                Box(cardTitle.rectTransform, 24, 28, cardW - 48, 44);
                var cardSub = PanelText(cardRect, "Sub", $"{preset.Note}  ·  {BrowserBookmarkRules.HostDisplay(preset.Url)}", Style.smallSize * 0.92f, Style.muted);
                Box(cardSub.rectTransform, 24, 84, cardW - 48, 34);
            }

            // Right sidebar: pinned Bilibili big-screen handoff card (when on BV/ep/ss/av) + [常用书签 / 网页视频] tabs.
            var biliCard = Rect(panel, "BiliHandoffCard");
            Box(biliCard, right, vpY, sidebar, 178f);
            RoundedSurface(biliCard, new Color(0.14f, 0.24f, 0.36f, 0.94f), 14f, false);
            var biliBadge = PanelText(biliCard, "BiliBadge", "检测到 B 站视频", Style.smallSize, new Color(0.62f, 0.86f, 1f, 1f));
            Box(biliBadge.rectTransform, 14, 12, sidebar - 28, 30);
            var biliTitleText = PanelText(biliCard, "BiliTitle", "", Style.smallSize, Style.ink);
            biliTitleText.textWrappingMode = TextWrappingModes.Normal;
            Box(biliTitleText.rectTransform, 14, 44, sidebar - 28, 64);
            string activeBiliId = "", activeBiliUrl = "", activeBiliTitle = "";
            int activeBiliPage = 1;
            var biliPlayBtn = At(biliCard, "B站大屏播放",
                () => LaunchBilibiliFromBrowser(activeBiliUrl, activeBiliTitle, activeBiliId, activeBiliPage),
                14, 114, sidebar - 28, 50, true);
            biliPlayBtn.name = "BiliBigScreenPlay";
            biliCard.gameObject.SetActive(false);

            bool sidebarShowVideos = false;
            int bookmarkPage = 0;
            int videoPage = 0;
            int lastObservedVideoCount = 0;
            JArray videos = new();

            var tabBookmarksBtn = At(panel, "常用书签", null, right, vpY, sidebar * 0.485f, 46, true);
            var tabVideosBtn = At(panel, "网页视频", null, right + sidebar * 0.515f, vpY, sidebar * 0.485f, 46, false);
            var tabBookmarksLabel = tabBookmarksBtn.GetComponentInChildren<TMP_Text>(true);
            var tabVideosLabel = tabVideosBtn.GetComponentInChildren<TMP_Text>(true);

            var hint = PanelText(panel, "VideoHint", "腾讯/爱奇艺等加密流建议直接在网页内硬解并点全屏观看；检测到可用直链或 HLS/DASH 时会列在此处。", Style.smallSize, Style.muted);
            hint.textWrappingMode = TextWrappingModes.Normal;
            var choices = Rect(panel, "WebVideos");

            // Bottom bar sits safely at y = 922..978 (above mainCanvas toastBox at y = 990).
            const float bottomY = vpY + vpH + 16f;
            status = PanelText(panel, "BrowserStatus", "桌面模式 · 支持内嵌硬解、HLS/DASH 与 B 站转大屏", Style.smallSize, Style.muted);
            Box(status.rectTransform, 22, bottomY + 4, 738, 44);
            exitFsBtn = At(panel, "退出全屏", () => { if (!browserShowingWelcome) browser?.Call("history", -1); }, 768, bottomY, 120, 48, true);
            exitFsBtn.gameObject.SetActive(false);
            var favBtn = At(panel, "收藏", null, 898, bottomY, 134, 48);
            favBtn.name = "BrowserBookmarkToggle";
            var favLabel = favBtn.GetComponentInChildren<TMP_Text>(true);
            At(panel, "主页", ShowWelcomeHome, 1044, bottomY, 100, 48);
            scrollUpBtn = At(panel, "向上滚动", () => { if (!browserShowingWelcome) browser?.Call("scroll", -600); }, 1156, bottomY, 158, 48);
            scrollDownBtn = At(panel, "向下滚动", () => { if (!browserShowingWelcome) browser?.Call("scroll", 600); }, 1326, bottomY, 158, 48);
            scrollUpBtn.interactable = scrollDownBtn.interactable = false;

            edit = Input(panel, "", "网页输入", Style, null);
            edit.name = "BrowserField";
            foreach (var b in edit.GetComponentsInChildren<Button>(true)) b.gameObject.SetActive(false);
            Box((RectTransform)edit.transform, right, bottomY, sidebar, 50);
            edit.onValueChanged.AddListener(s => browser?.Call("text", s, false));
            edit.onSubmit.AddListener(s => browser?.Call("text", s, true));
            edit.onEndEdit.AddListener(_ => { edit.SetTextWithoutNotify(""); edit.gameObject.SetActive(false); });
            edit.gameObject.SetActive(false);

            var prev = At(panel, "上一页", null, right, vpY + vpH - 50f, sidebar * .48f, 48);
            var next = At(panel, "下一页", null, right + sidebar * .52f, vpY + vpH - 50f, sidebar * .48f, 48);

            void UpdateBookmarkButtonState()
            {
                bool hasUrl = !browserShowingWelcome && !string.IsNullOrEmpty(browserCurrentUrl) &&
                    BrowserBookmarkRules.TryNormalizeUrl(browserCurrentUrl, out _);
                favBtn.interactable = hasUrl;
                bool saved = hasUrl && BrowserBookmarkRules.Contains(customBookmarks, browserCurrentUrl);
                if (favLabel) favLabel.text = saved ? "已收藏" : "收藏";
                SetPillSelected(favBtn, saved);
            }
            refreshBookmarkBtn = UpdateBookmarkButtonState;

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
                    refreshSidebar?.Invoke();
                }
            });

            void RenderSidebar()
            {
                bool hasBili = !browserShowingWelcome && !string.IsNullOrEmpty(activeBiliUrl);
                biliCard.gameObject.SetActive(hasBili);
                float topY = hasBili ? vpY + 190f : vpY;
                Box((RectTransform)tabBookmarksBtn.transform, right, topY, sidebar * 0.485f, 46);
                Box((RectTransform)tabVideosBtn.transform, right + sidebar * 0.515f, topY, sidebar * 0.485f, 46);
                if (tabBookmarksLabel) tabBookmarksLabel.text = "常用书签";
                if (tabVideosLabel) tabVideosLabel.text = videos.Count > 0 ? $"网页视频·{videos.Count}" : "网页视频";
                SetPillSelected(tabBookmarksBtn, !sidebarShowVideos);
                SetPillSelected(tabVideosBtn, sidebarShowVideos);

                float contentTop = topY + 58f;
                float listBottom = vpY + vpH - 58f;
                Clear(choices);

                if (!sidebarShowVideos)
                {
                    hint.gameObject.SetActive(false);
                    float listH = Mathf.Max(80f, listBottom - contentTop);
                    Box(choices, right, contentTop, sidebar, listH);

                    var items = BrowserBookmarkRules.MergeDisplayList(customBookmarks);
                    const float rowH = 74f;
                    int perPage = Mathf.Max(1, Mathf.FloorToInt(listH / rowH));
                    bookmarkPage = Mathf.Clamp(bookmarkPage, 0, Mathf.Max(0, (items.Count - 1) / perPage));
                    prev.gameObject.SetActive(bookmarkPage > 0);
                    next.gameObject.SetActive((bookmarkPage + 1) * perPage < items.Count);

                    string currentHost = BrowserBookmarkRules.HostDisplay(browserCurrentUrl);
                    for (int slot = 0; slot < perPage && bookmarkPage * perPage + slot < items.Count; slot++)
                    {
                        var bm = items[bookmarkPage * perPage + slot];
                        float y = slot * rowH;
                        bool removable = !bm.BuiltIn;
                        float btnW = removable ? sidebar - 58f : sidebar;
                        bool activeSite = !browserShowingWelcome && !string.IsNullOrEmpty(currentHost) &&
                            string.Equals(BrowserBookmarkRules.HostDisplay(bm.Url), currentHost, StringComparison.OrdinalIgnoreCase);

                        var rowRect = Rect(choices, "SideBm_" + bm.Name);
                        Box(rowRect, 0, y, btnW, 64f);
                        var rowBg = RoundedSurface(rowRect, activeSite ? new Color(0.18f, 0.30f, 0.44f, 0.94f) : new Color(0.15f, 0.17f, 0.22f, 0.90f), 12f, true);
                        var rowBtn = AttachButton(rowRect, rowBg);
                        rowBtn.name = "SideBookmark_" + bm.Name;
                        string targetUrl = bm.Url;
                        rowBtn.onClick.AddListener(() => NavigateTo(targetUrl));

                        var nameText = PanelText(rowRect, "Name", bm.Name, Style.smallSize * 1.02f, Style.ink);
                        Box(nameText.rectTransform, 14, 8, btnW - 28, 26);
                        string subLabel = removable
                            ? "自选 · " + BrowserBookmarkRules.HostDisplay(bm.Url)
                            : (string.IsNullOrEmpty(bm.Note) ? BrowserBookmarkRules.HostDisplay(bm.Url) : bm.Note);
                        var subText = PanelText(rowRect, "Sub", subLabel, Style.smallSize * 0.80f, Style.muted);
                        Box(subText.rectTransform, 14, 34, btnW - 28, 22);

                        if (removable)
                        {
                            string removeUrl = bm.Url;
                            var del = At(choices, "×", () =>
                            {
                                customBookmarks = BrowserBookmarkRules.RemoveCustom(customBookmarks, removeUrl);
                                SaveCustomBookmarks();
                                UpdateBookmarkButtonState();
                                RenderSidebar();
                            }, sidebar - 50f, y + 8f, 50f, 48f);
                            del.name = "DelBookmark_" + slot;
                        }
                    }
                    return;
                }

                Box(hint.rectTransform, right, contentTop, sidebar, 68f);
                hint.gameObject.SetActive(videos.Count == 0);
                float videoListTop = contentTop + (videos.Count > 0 ? 0f : 74f);
                float videoListH = Mathf.Max(96f, listBottom - videoListTop);
                Box(choices, right, videoListTop, sidebar, videoListH);

                int videoPerPage = Mathf.Max(1, Mathf.FloorToInt(videoListH / 94f));
                videoPage = Mathf.Clamp(videoPage, 0, Mathf.Max(0, (videos.Count - 1) / videoPerPage));
                prev.gameObject.SetActive(videoPage > 0);
                next.gameObject.SetActive((videoPage + 1) * videoPerPage < videos.Count);
                for (int slot = 0; slot < videoPerPage && videoPage * videoPerPage + slot < videos.Count; slot++)
                {
                    var v = videos[videoPage * videoPerPage + slot];
                    int id = (int)v["id"];
                    float y = slot * 94f;
                    var b = At(choices, "播放 " + v["type"], () => browser?.Call("play", id), 0, y, sidebar, 48, !hasBili && slot == 0);
                    b.name = "WebVideo" + id;
                    var label = PanelText(choices, "File", $"{v["host"]} / {v["name"]}", Style.smallSize * .86f, Style.muted);
                    label.richText = false;
                    Box(label.rectTransform, 4, y + 50f, sidebar - 8, 36);
                }
            }
            refreshSidebar = RenderSidebar;

            tabBookmarksBtn.onClick.AddListener(() => { sidebarShowVideos = false; RenderSidebar(); });
            tabVideosBtn.onClick.AddListener(() => { sidebarShowVideos = true; RenderSidebar(); });
            prev.onClick.AddListener(() =>
            {
                if (sidebarShowVideos) videoPage--; else bookmarkPage--;
                RenderSidebar();
            });
            next.onClick.AddListener(() =>
            {
                if (sidebarShowVideos) videoPage++; else bookmarkPage++;
                RenderSidebar();
            });
            UpdateBookmarkButtonState();
            RenderSidebar();

#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                browser = new AndroidJavaObject("com.abplayer.xr.WebBrowserBridge");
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
                    if (!string.IsNullOrEmpty(state))
                    {
                        var snapshot = JObject.Parse(state);
                        string url = (string)snapshot["url"] ?? "";
                        browserCurrentTitle = (string)snapshot["title"] ?? "";
                        if (!string.IsNullOrEmpty(url))
                        {
                            browserCurrentUrl = url;
                            if (!browserShowingWelcome && welcomeRoot && welcomeRoot.gameObject.activeSelf)
                                welcomeRoot.gameObject.SetActive(false);
                            if (url != lastAddress)
                            {
                                lastAddress = url;
                                if (!address.isFocused) address.SetTextWithoutNotify(url);
                                videoPage = 0;
                                lastObservedVideoCount = 0;
                            }
                        }
                        browserCanGoBack = (bool?)snapshot["back"] == true;
                        browserCanGoForward = (bool?)snapshot["forward"] == true;
                        browserHtml5Fullscreen = !browserShowingWelcome && (bool?)snapshot["fullscreen"] == true;

                        bool isLoading = (bool?)snapshot["loading"] == true;
                        int progress = (int?)snapshot["progress"] ?? 0;
                        bool hwAccel = (bool?)snapshot["hwAccelerated"] == true;
                        browserHwAccelerated = hwAccel;
                        bool isolated = (bool?)snapshot["isolated"] == true;
                        string msg = (string)snapshot["message"] ?? "";
                        if (!browserShowingWelcome)
                        {
                            if (!string.IsNullOrEmpty(msg))
                                status.text = isLoading && progress > 0 && progress < 100 ? $"{msg} {progress}%" : msg;
                            else if (isLoading && progress > 0 && progress < 100)
                                status.text = $"正在载入 {progress}%…";
                            else
                                status.text = (hwAccel ? "硬件 1080p 渲染 · " : "") + (isolated
                                    ? "摇杆/拖拽滚动，点击输入框调用键盘"
                                    : "摇杆/拖拽滚动（无独立档案，大屏不带 Cookie）");
                        }

                        var bili = snapshot["bilibili"] as JObject;
                        if (bili != null)
                        {
                            activeBiliId = (string)bili["id"] ?? "";
                            activeBiliUrl = (string)bili["url"] ?? "";
                            activeBiliTitle = (string)bili["title"] ?? activeBiliId;
                            activeBiliPage = (int?)bili["page"] ?? 1;
                            biliBadge.text = activeBiliPage > 1
                                ? $"B 站视频 · {activeBiliId} P{activeBiliPage}"
                                : $"B 站视频 · {activeBiliId}";
                            biliTitleText.text = activeBiliTitle;
                        }
                        else
                        {
                            activeBiliId = activeBiliUrl = activeBiliTitle = "";
                            activeBiliPage = 1;
                        }

                        videos = snapshot["videos"] as JArray ?? new JArray();
                        if (lastObservedVideoCount == 0 && videos.Count > 0)
                        {
                            for (int i = 0; i < videos.Count; i++)
                            {
                                string t = (string)videos[i]?["type"] ?? "";
                                if (t == "HLS" || t == "DASH") { sidebarShowVideos = true; break; }
                            }
                        }
                        lastObservedVideoCount = videos.Count;
                        ApplyBrowserModeState();
                    }

                    string focus = browser.Call<string>("pollFocus");
                    if (!string.IsNullOrEmpty(focus) && !browserShowingWelcome)
                    {
                        var input = JObject.Parse(focus);
                        edit.gameObject.SetActive(true);
                        edit.contentType = (bool)input["secret"] ? TMP_InputField.ContentType.Password : TMP_InputField.ContentType.Standard;
                        edit.SetTextWithoutNotify((string)input["text"] ?? "");
                        edit.GetComponent<QuestInputFieldKeyboardHelper>()?.FocusAndOpenKeyboard();
                    }

                    yield return tick;
                }
            }
#else
            status.text = "硬件 Surface 浏览器仅在头显上运行";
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
            // Allow page + in-page HTML5 video to render frames on the 1080p OVROverlay surface.
            float dwellUntil = Time.realtimeSinceStartup + 6f;
            while (Time.realtimeSinceStartup < dwellUntil) yield return null;

            var ovr = home.BrowserOverlay;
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
#endif
        }
    }
#endif
}
