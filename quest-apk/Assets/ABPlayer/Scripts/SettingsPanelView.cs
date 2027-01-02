using System;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using TMPro;

namespace ABPlayer
{
    public partial class SettingsPanelView : MonoBehaviour
    {
        public Button settingsButton;
        public Button backButton;
        public TMP_Text versionCode;

        TMP_InputField avm, spatial, accessToken, webLoginInput;
        TMP_Text status, serviceSummary, audioHint, depthCalibrationSummary;
        RawImage loginCode, webLoginImage;
        Texture2D webLoginTexture;
        RectTransform loginPanel, loginBackdrop, webLoginHost, qrLoginHost;
        RectTransform sidebarPanel, sidebarBackdrop, sidebarListRoot;
        CanvasGroup sidebarGroup;
        Button webModeTabButton, qrModeTabButton, webReloadButton, manageSidebarButton;
        CanvasGroup loginGroup;
        TMP_Text loginHint;
        Coroutine login;
        bool useQrLoginTab, syncingWebInput;
        int lastWebFocusEpoch;
#if UNITY_ANDROID && !UNITY_EDITOR
        AndroidJavaClass biliWebBridgeClass;
#endif
        readonly Tween loginFade = new();
        readonly Tween sidebarFade = new();
        IDisposable viewChanges, overlayChanges;
        Button[] audioModeButtons, audioPresetButtons, depthPresetButtons;
        Button followSceneReverbButton, spatialEnvironmentButton, cameraPermissionButton, showAvmLibraryButton, showCloudDriveButton, showEmbyButton, loginBilibiliButton, logoutBilibiliButton;
        Button bilibiliOverseasButton;
        Button ambienceButton, globalGesturesButton;
        Button pcAutoEnhanceButton, cinemaRefreshMatchButton;
        Button openDepthCalibrationButton, resetDepthCalibrationButton;
        Button preferPartSwitchButton;
        OnDeviceDepthController subscribedDepth;
        MyVulkanSurfacePlugin subscribedPlayer;
#if ABPLAYER_PICO
        Button inputPermissionButton, picoFlipButton, picoSurfaceFlipButton, hideGazeCursorButton, homeGridButton, picoDepthEngineButton;
        Button picoExtremeButton;
#endif

        public static SettingsPanelView Instance { get; private set; }

        const float LabelFontSize = 23f;
        const float ControlFontSize = 20f;

        static readonly (string id, string label, int mode)[] AudioModes =
        {
            ("AudioModeAnchored", "屏幕锚定", SpatialAudioBridge.ModeAnchored),
            ("AudioModeSpatial", "空间音效", SpatialAudioBridge.ModeSpatial),
            ("AudioModeOff", "原声透传", SpatialAudioBridge.ModeOff),
        };

        ConnectionSettingsStore Store => PlayerApp.GetNetworkManager()?.Connections;

        private void Start()
        {
            Instance = this;
            if (settingsButton != null) settingsButton.onClick.AddListener(OpenSettings);
            if (backButton != null) backButton.onClick.AddListener(GoBack);
            if (versionCode != null) versionCode.text = Application.version;
            if (!avm) BuildConnectionForm();
            var view = PlayerApp.GetViewModel();
            if (view != null)
            {
                viewChanges = view.CurrentView.Subscribe(OnViewChanged);
                overlayChanges = view.SettingsOverlayOpen.Subscribe(open =>
                {
                    if (view.CurrentView.Value?.IsFeedStream == true)
                        OnViewChanged(open ? ViewModel.PlayerView.SettingsView : view.CurrentView.Value);
                });
            }
            SpatialAudioBridge.Changed -= RefreshAudioControls;
            SpatialAudioBridge.Changed += RefreshAudioControls;
            VirtualEnvironmentManager.EnvironmentChanged -= OnVirtualEnvironmentChanged;
            VirtualEnvironmentManager.EnvironmentChanged += OnVirtualEnvironmentChanged;
            PassthroughCameraCaptureManager.PermissionChanged -= RefreshPermissionControl;
            PassthroughCameraCaptureManager.PermissionChanged += RefreshPermissionControl;
            VideoPlayerManager.PreferPartSwitchChanged -= RefreshPreferPartSwitchToggle;
            VideoPlayerManager.PreferPartSwitchChanged += RefreshPreferPartSwitchToggle;
#if ABPLAYER_PICO
            PicoGazePinch.PermissionsUpdated -= RefreshPermissionControl;
            PicoGazePinch.PermissionsUpdated += RefreshPermissionControl;
#endif
            var repo = PlayerApp.GetNetworkManager()?.Catalog;
            if (repo != null)
            {
                repo.CapabilitiesChanged -= OnCapabilitiesChanged;
                repo.CapabilitiesChanged += OnCapabilitiesChanged;
            }
        }

        void OnApplicationFocus(bool focused)
        {
            if (focused) RefreshPermissionControl();
        }

        void OnViewChanged(ViewModel.PlayerView view)
        {
            if (view?.ViewType != ViewModel.PlayerViewType.Settings)
            {
                CloseLogin();
                CloseSidebarManager();
                if (avm && avm.isFocused) avm.DeactivateInputField();
                if (spatial && spatial.isFocused) spatial.DeactivateInputField();
                if (accessToken)
                {
                    if (accessToken.isFocused) accessToken.DeactivateInputField();
                    accessToken.SetTextWithoutNotify("");
                }
                return;
            }
            if (!avm) BuildConnectionForm();
            RefreshAudioControls();
            RefreshDepthCalibrationControls();
            var store = Store;
            if (avm && store != null)
            {
                avm.SetTextWithoutNotify(store.AvmOrigin);
                spatial.SetTextWithoutNotify(store.SpatialOrigin);
                accessToken.SetTextWithoutNotify("");
                UpdateTokenHint();
            }
            if (status) status.text = PlayerApp.GetViewModel()?.SettingsOverlayOpen.Value == true
                ? "视频继续播放，返回即可收起设置。切换在线清晰度时会重建解码器并续播。" : "";
            RefreshServiceAndAccountStatus();
            RefreshAvmToggle();
            RefreshBilibiliOverseasToggle();
            RefreshGlobalGesturesToggle();
            RefreshEnhanceToggles();
            RefreshPreferPartSwitchToggle();
#if ABPLAYER_PICO
            RefreshHideGazeCursorToggle();
            RefreshHomeGrid();
#endif
            RefreshPermissionControl();
        }

        void BuildConnectionForm()
        {
            if (!versionCode) return;
            var appearance = CatalogAppearance.Active;
            // The authored version row is inside the same Settings canvas and ray surface as its back button.
            var panel = versionCode.transform.parent.parent;
            var root = new GameObject("AVM connections", typeof(RectTransform)).GetComponent<RectTransform>();
            root.SetParent(panel, false);
            root.gameObject.layer = panel.gameObject.layer;
            root.anchorMin = Vector2.zero;
            root.anchorMax = Vector2.one;
            root.offsetMin = root.offsetMax = Vector2.zero;

#if ABPLAYER_PICO
            avm = Field("AvmOrigin", "AVM 片匣地址（可选）", 278f, false, "可选，留空不启用，如 http://主机:18770");
            spatial = Field("SpatialOrigin", "PC 3D 转换地址（可选）", 216f, false, "可选，留空不启用，如 http://主机:18790");
#else
            avm = Field("AvmOrigin", "AVM 片匣地址（可选）", 278f, false, "可选，留空不启用，如 http://主机:8770");
            spatial = Field("SpatialOrigin", "PC 3D 转换地址（可选）", 216f, false, "可选，留空不启用，如 http://主机:8790");
#endif
            accessToken = Field("AvmToken", "AVM 片匣访问令牌", 154f, true, "输入访问令牌");
            avm.onValueChanged.AddListener(_ => UpdateTokenHint());

            // Camera access is optional. Hand and gaze permissions are independent.
            cameraPermissionButton = CatalogWidgets.PillButton(root, "开启实景毛玻璃权限",
                PassthroughCameraCaptureManager.RequestCameraPermission, appearance, false, false, ControlFontSize);
            cameraPermissionButton.name = "EnablePassthroughGlassPermission";
            Place((RectTransform)cameraPermissionButton.transform, -778f, 88f, 244f, 44f);
#if ABPLAYER_PICO
            inputPermissionButton = CatalogWidgets.PillButton(root, "授权手势定位",
                PicoGazePinch.RequestInputPermissions, appearance, false, false, ControlFontSize);
            inputPermissionButton.name = "EnablePicoInput";
            Place((RectTransform)inputPermissionButton.transform, -548f, 88f, 196f, 44f);
            picoFlipButton = ActionButton("TogglePicoUiFlip", "界面上下翻转", -330f, 220f, TogglePicoUiFlip);
            RefreshPicoUiFlip();
#endif

            // Dedicated "侧栏显示" row so the primary action row at y=88 never overflows.
#if ABPLAYER_PICO
            Label("SidebarVisibilityLabel", "主页与侧栏", -818f, 32f, 144f);
            homeGridButton = CatalogWidgets.PillButton(root, "主页 5×4：关", ToggleHomeGrid,
                appearance, false, false, ControlFontSize);
            homeGridButton.name = "ToggleHomeGrid";
            Place((RectTransform)homeGridButton.transform, -620f, 32f, 224f, 44f);
            RefreshHomeGrid();

            showAvmLibraryButton = CatalogWidgets.PillButton(root, "显示 AVM 片匣：开",
                ToggleAvmLibrary, appearance, Store == null || Store.AvmEnabled, false, ControlFontSize);
            showAvmLibraryButton.name = "ToggleAvmLibrary";
            Place((RectTransform)showAvmLibraryButton.transform, -366f, 32f, 256f, 44f);

            showCloudDriveButton = CatalogWidgets.PillButton(root, "显示网盘：开",
                ToggleCloudDrive, appearance, Store == null || Store.CloudDriveEnabled, false, ControlFontSize);
            showCloudDriveButton.name = "ToggleCloudDrive";
            Place((RectTransform)showCloudDriveButton.transform, -114f, 32f, 220f, 44f);

            showEmbyButton = CatalogWidgets.PillButton(root, "显示 Emby：开",
                ToggleEmby, appearance, Store == null || Store.EmbyEnabled, false, ControlFontSize);
            showEmbyButton.name = "ToggleEmby";
            Place((RectTransform)showEmbyButton.transform, 120f, 32f, 220f, 44f);

            manageSidebarButton = CatalogWidgets.PillButton(root, "自定义侧栏 ›",
                OpenSidebarManager, appearance, false, false, ControlFontSize);
            manageSidebarButton.name = "ManageSidebarButton";
            Place((RectTransform)manageSidebarButton.transform, 354f, 32f, 220f, 44f);
#else
            Label("SidebarVisibilityLabel", "侧栏显示", -650f, 32f, 500f);
            showAvmLibraryButton = CatalogWidgets.PillButton(root, "显示 AVM 片匣：开",
                ToggleAvmLibrary, appearance, Store == null || Store.AvmEnabled, false, ControlFontSize);
            showAvmLibraryButton.name = "ToggleAvmLibrary";
            Place((RectTransform)showAvmLibraryButton.transform, -456f, 32f, 252f, 44f);

            showCloudDriveButton = CatalogWidgets.PillButton(root, "显示网盘：开",
                ToggleCloudDrive, appearance, Store == null || Store.CloudDriveEnabled, false, ControlFontSize);
            showCloudDriveButton.name = "ToggleCloudDrive";
            Place((RectTransform)showCloudDriveButton.transform, -204f, 32f, 224f, 44f);

            showEmbyButton = CatalogWidgets.PillButton(root, "显示 Emby：开",
                ToggleEmby, appearance, Store == null || Store.EmbyEnabled, false, ControlFontSize);
            showEmbyButton.name = "ToggleEmby";
            Place((RectTransform)showEmbyButton.transform, 34f, 32f, 224f, 44f);

            manageSidebarButton = CatalogWidgets.PillButton(root, "自定义侧栏 ›",
                OpenSidebarManager, appearance, false, false, ControlFontSize);
            manageSidebarButton.name = "ManageSidebarButton";
            Place((RectTransform)manageSidebarButton.transform, 272f, 32f, 220f, 44f);
#endif

            if (GlobalHandGestures.Available)
            {
                globalGesturesButton = CatalogWidgets.PillButton(root, "全局手势：开",
                    ToggleGlobalGestures, appearance, GlobalHandGestures.Enabled, false, ControlFontSize);
                globalGesturesButton.name = "ToggleGlobalGestures";
                Place((RectTransform)globalGesturesButton.transform, 696f, 32f, 264f, 44f);
                RefreshGlobalGesturesToggle();
            }

            RefreshAvmToggle();

            var save = ActionButton("SaveConnections", "保存连接设置", -124f, 152f, SaveConnections);
            var clear = ActionButton("ClearToken", "清除令牌", 48f, 152f, ClearToken);
            bilibiliOverseasButton = ActionButton("ToggleBilibiliOverseasCompatibility", "B站海外兼容模式", 281f, 274f, ToggleBilibiliOverseas);
            RefreshBilibiliOverseasToggle();
            loginBilibiliButton = ActionButton("LoginBilibili", "B站登录", 548f, 220f, StartLogin);
            logoutBilibiliButton = ActionButton("LogoutBilibili", "退出 B站", 752f, 150f, LogoutBilibili);
            logoutBilibiliButton.gameObject.SetActive(false);

            serviceSummary = CatalogWidgets.PanelText(root, "ServiceAvailabilitySummary", "", 17.5f, new Color(1f, 1f, 1f, 0.80f));
            Place(serviceSummary.rectTransform, 0f, -12f, 1780f, 28f);

            status = CatalogWidgets.PanelText(root, "ConnectionStatus", "", 19f, new Color(1f, 1f, 1f, 0.94f));
            Place(status.rectTransform, 0f, -42f, 1780f, 28f);

            // Spatial Audio section
            var dividerRect = CatalogWidgets.Rect(root, "AudioDivider");
            Place(dividerRect, 0f, -66f, 1800f, 2f);
            var dividerImg = dividerRect.gameObject.AddComponent<Image>();
            dividerImg.color = new Color(1f, 1f, 1f, 0.16f);
            dividerImg.raycastTarget = false;

            Label("AudioModeLabel", "空间音频模式", -650f, -104f, 500f);
            audioModeButtons = new Button[AudioModes.Length];
            for (int i = 0; i < AudioModes.Length; i++)
            {
                var spec = AudioModes[i];
                var btn = CatalogWidgets.PillButton(root, spec.label,
                    () => SpatialAudioBridge.SetMode(spec.mode), appearance,
                    SpatialAudioBridge.Mode == spec.mode, false, ControlFontSize);
                btn.name = spec.id;
                Place((RectTransform)btn.transform, 77f + i * 204f, -104f, 186f, 44f);
                audioModeButtons[i] = btn;
            }

            Label("AudioPresetLabel", "音效预设", -650f, -158f, 500f);
            int presetCount = Mathf.Min(5, SpatialAudioBridge.PresetCount);
            audioPresetButtons = new Button[presetCount];
            for (int i = 0; i < presetCount; i++)
            {
                int presetIndex = i;
                string caption = SpatialAudioBridge.PresetDisplayName(presetIndex);
                var btn = CatalogWidgets.PillButton(root, caption,
                    () => SpatialAudioBridge.SetPreset(presetIndex), appearance,
                    SpatialAudioBridge.Preset == presetIndex, false, ControlFontSize);
                btn.name = "AudioPreset" + SpatialAudioBridge.PresetName(presetIndex);
                Place((RectTransform)btn.transform, 61f + i * 170f, -158f, 154f, 44f);
                audioPresetButtons[i] = btn;
            }

            Label("AudioReverbLabel", "空间环境与混响", -650f, -212f, 500f);
            ambienceButton = CatalogWidgets.PillButton(root, "环境声：" + SpatialAudioBridge.AmbienceLevelDisplayName,
                () => SpatialAudioBridge.CycleAmbienceLevel(),
                appearance, SpatialAudioBridge.AmbienceEnabled, false, ControlFontSize);
            ambienceButton.name = "AudioAmbience";
            Place((RectTransform)ambienceButton.transform, -124f, -212f, 184f, 44f);

            followSceneReverbButton = CatalogWidgets.PillButton(root, "跟随场景混响",
                () => SpatialAudioBridge.SetFollowSceneReverb(!SpatialAudioBridge.FollowSceneReverb),
                appearance, SpatialAudioBridge.FollowSceneReverb, false, ControlFontSize);
            followSceneReverbButton.name = "AudioFollowSceneReverb";
            Place((RectTransform)followSceneReverbButton.transform, 94f, -212f, 220f, 44f);

            spatialEnvironmentButton = CatalogWidgets.PillButton(root, "环境：透视空间",
                () => EnvironmentDockButton.Instance?.OpenPopupFromExternal(),
                appearance, false, false, ControlFontSize);
            spatialEnvironmentButton.name = "SettingsSpatialEnvironment";
            Place((RectTransform)spatialEnvironmentButton.transform, 356f, -212f, 272f, 44f);

            preferPartSwitchButton = CatalogWidgets.PillButton(root, "多集切分集：开",
                TogglePreferPartSwitch, appearance, VideoPlayerManager.PreferPartSwitch, false, ControlFontSize);
            preferPartSwitchButton.name = "TogglePreferPartSwitch";
            Place((RectTransform)preferPartSwitchButton.transform, 678f, -212f, 324f, 44f);
            RefreshPreferPartSwitchToggle();

            audioHint = CatalogWidgets.PanelText(root, "AudioHint", "", 17f, new Color(1f, 1f, 1f, 0.85f));
            Place(audioHint.rectTransform, 0f, -254f, 1780f, 28f);

            var enhanceDivider = CatalogWidgets.Rect(root, "VideoEnhanceDivider");
            Place(enhanceDivider, 0f, -278f, 1800f, 2f);
            var enhanceDividerImg = enhanceDivider.gameObject.AddComponent<Image>();
            enhanceDividerImg.color = new Color(1f, 1f, 1f, 0.16f);
            enhanceDividerImg.raycastTarget = false;

            Label("VideoEnhanceLabel", "画质与帧率", -650f, -316f, 500f);
            pcAutoEnhanceButton = CatalogWidgets.PillButton(root, "PC 自动画质增强：开",
                TogglePcAutoEnhance, appearance,
                VideoEnhanceController.Instance == null || VideoEnhanceController.Instance.AllowPcAutoEnhance,
                false, ControlFontSize);
            pcAutoEnhanceButton.name = "TogglePcAutoEnhance";
            Place((RectTransform)pcAutoEnhanceButton.transform, -74f, -316f, 336f, 44f);

            cinemaRefreshMatchButton = CatalogWidgets.PillButton(root, "影院刷新率匹配：关",
                ToggleCinemaRefreshMatch, appearance,
                VideoEnhanceController.Instance != null && VideoEnhanceController.Instance.CinemaRefreshMatchEnabled,
                false, ControlFontSize);
            cinemaRefreshMatchButton.name = "ToggleCinemaRefreshMatch";
            Place((RectTransform)cinemaRefreshMatchButton.transform, 294f, -316f, 356f, 44f);
            RefreshEnhanceToggles();
#if ABPLAYER_PICO
            hideGazeCursorButton = CatalogWidgets.PillButton(root, "眼追隐藏光标白点：开",
                ToggleHideGazeCursor, appearance, PicoGazePinch.HideGazeCursor, false, ControlFontSize);
            hideGazeCursorButton.name = "ToggleHideGazeCursor";
            Place((RectTransform)hideGazeCursorButton.transform, 660f, -316f, 328f, 44f);
            hideGazeCursorButton.gameObject.SetActive(!PicoDevice.IsFourSeries);
            cinemaRefreshMatchButton.gameObject.SetActive(!PicoDevice.IsFourSeries);
            if (PicoDevice.IsFourSeries)
            {
                picoSurfaceFlipButton = CatalogWidgets.PillButton(root, "视频与网页上下翻转",
                    () => { Haptics.Click(); PicoUiOrientation.Toggle(surface: true); RefreshPicoUiFlip(); },
                    appearance, PicoUiOrientation.SurfaceFlipY, false, ControlFontSize);
                picoSurfaceFlipButton.name = "TogglePicoSurfaceFlip";
                Place((RectTransform)picoSurfaceFlipButton.transform, 294f, -316f, 356f, 44f);
                RefreshPicoUiFlip();
            }
            RefreshHideGazeCursorToggle();
#endif

            // On-Device 2D->3D visual calibration section (presets + live big-screen demo entry)
            var depthDivider = CatalogWidgets.Rect(root, "DepthCalibrationDivider");
            Place(depthDivider, 0f, -352f, 1800f, 2f);
            var depthDividerImg = depthDivider.gameObject.AddComponent<Image>();
            depthDividerImg.color = new Color(1f, 1f, 1f, 0.16f);
            depthDividerImg.raycastTarget = false;

            Label("DepthCalibrationLabel", "端侧 2D→3D 视觉调校", -650f, -392f, 500f);
            OnDeviceDepthPreset[] depthPresets =
            {
                OnDeviceDepthPreset.Comfort,
                OnDeviceDepthPreset.Standard,
                OnDeviceDepthPreset.Strong
            };
            depthPresetButtons = new Button[depthPresets.Length];
            for (int i = 0; i < depthPresets.Length; i++)
            {
                var preset = depthPresets[i];
                var btn = CatalogWidgets.PillButton(root, OnDeviceDepthController.PresetLabel(preset),
                    () => SelectDepthPreset(preset), appearance, false, false, ControlFontSize);
                btn.name = "SettingsDepthPreset_" + preset;
                Place((RectTransform)btn.transform, 46f + i * 140f, -392f, 128f, 44f);
                depthPresetButtons[i] = btn;
            }

            openDepthCalibrationButton = CatalogWidgets.PillButton(root, "进入示例调校 ›",
                OpenDepthCalibrationDemo, appearance, false, false, ControlFontSize);
            openDepthCalibrationButton.name = "OpenDepthCalibrationDemo";
            Place((RectTransform)openDepthCalibrationButton.transform, 548f, -392f, 236f, 44f);

            resetDepthCalibrationButton = CatalogWidgets.PillButton(root, "恢复默认",
                ResetDepthCalibrationDefaults, appearance, false, false, 18f);
            resetDepthCalibrationButton.name = "ResetDepthCalibration";
            Place((RectTransform)resetDepthCalibrationButton.transform, 754f, -392f, 140f, 44f);

            depthCalibrationSummary = CatalogWidgets.PanelText(root, "DepthCalibrationSummary", "", 17f, new Color(1f, 1f, 1f, 0.85f));
            Place(depthCalibrationSummary.rectTransform, 0f, -436f, 1780f, 30f);

#if ABPLAYER_PICO
            BuildPicoPages(root, appearance, save, clear);
#endif
            loginBackdrop = CatalogWidgets.Rect(root, "扫码遮罩");
            CatalogWidgets.Stretch(loginBackdrop);
            var backdropImg = CatalogWidgets.Surface(loginBackdrop, new Color(0f, 0f, 0f, 0.48f), true, null);
            var backdropBtn = CatalogWidgets.AttachButton(loginBackdrop, backdropImg);
            backdropBtn.onClick.AddListener(CloseLogin);
            loginBackdrop.SetAsLastSibling();
            loginBackdrop.gameObject.SetActive(false);

            loginPanel = CatalogWidgets.Rect(root, "扫码登录");
            Place(loginPanel, 0f, 6f, 860f, 790f);
            CatalogWidgets.MenuSurface(loginPanel, appearance);
            loginGroup = loginPanel.gameObject.AddComponent<CanvasGroup>();

            webModeTabButton = CatalogWidgets.PillButton(loginPanel, "短信 / 密码直登", () => SwitchLoginTab(qrMode: false), appearance, true, false, 18f);
            webModeTabButton.name = "WebLoginTab";
            Place((RectTransform)webModeTabButton.transform, -230f, 352f, 210f, 44f);

            qrModeTabButton = CatalogWidgets.PillButton(loginPanel, "二维码", () => SwitchLoginTab(qrMode: true), appearance, false, false, 18f);
            qrModeTabButton.name = "QrLoginTab";
            Place((RectTransform)qrModeTabButton.transform, -44f, 352f, 130f, 44f);

            var close = CatalogWidgets.PillButton(loginPanel, "关闭", CloseLogin, appearance, false, false, 18f);
            close.name = "CloseLogin";
            Place((RectTransform)close.transform, 338f, 352f, 120f, 44f);

            loginHint = CatalogWidgets.PanelText(loginPanel, "说明", "", 18f, appearance.ink, true);
            Place(loginHint.rectTransform, 0f, 304f, 790f, 34f);

            // 1. In-headset Android WebView container (680x580 interactive surface + native VR keyboard input bar)
            webLoginHost = CatalogWidgets.Rect(loginPanel, "网页直登容器");
            CatalogWidgets.Stretch(webLoginHost);

            var webFrame = CatalogWidgets.Rect(webLoginHost, "网页画布底板");
            Place(webFrame, 0f, -6f, 688f, 588f);
            CatalogWidgets.RoundedSurface(webFrame, new Color(1f, 1f, 1f, 0.14f), 14f, false);

            webLoginImage = CatalogWidgets.Rect(webLoginHost, "B站登录网页").gameObject.AddComponent<RawImage>();
            Place(webLoginImage.rectTransform, 0f, -6f, 680f, 580f);
            webLoginImage.color = Color.white;
            webLoginImage.raycastTarget = true;
            var pointerForwarder = webLoginImage.gameObject.AddComponent<WebLoginPointerSurface>();
            pointerForwarder.Touch = ForwardWebPointer;
            pointerForwarder.Scroll = ForwardWebScroll;

            webLoginInput = CatalogWidgets.Input(webLoginHost, "", "键盘输入", appearance, null);
            webLoginInput.name = "WebLoginKeyboardInput";
            foreach (var icon in webLoginInput.GetComponentsInChildren<Button>(true)) icon.gameObject.SetActive(false);
            Place((RectTransform)webLoginInput.transform, -68f, -342f, 544f, 48f);
            webLoginInput.lineType = TMP_InputField.LineType.SingleLine;
            webLoginInput.keyboardType = TouchScreenKeyboardType.Default;
            webLoginInput.shouldHideSoftKeyboard = false;
            webLoginInput.restoreOriginalTextOnEscape = false;
            webLoginInput.richText = false;
            webLoginInput.textComponent.richText = false;
            webLoginInput.pointSize = 19f;
            if (webLoginInput.placeholder is TMP_Text webPh)
                webPh.text = "点上方网页输入框后在此键入手机号 / 验证码 / 密码";
            webLoginInput.onValueChanged.AddListener(OnWebKeyboardInputChanged);

            webReloadButton = CatalogWidgets.PillButton(webLoginHost, "刷新网页", ReloadWebLoginPage, appearance, false, false, 17f);
            webReloadButton.name = "ReloadWebLogin";
            Place((RectTransform)webReloadButton.transform, 280f, -342f, 120f, 48f);

            // 2. Fallback QR container
            qrLoginHost = CatalogWidgets.Rect(loginPanel, "二维码容器");
            CatalogWidgets.Stretch(qrLoginHost);
            loginCode = CatalogWidgets.Rect(qrLoginHost, "B站登录码").gameObject.AddComponent<RawImage>();
            Place(loginCode.rectTransform, 0f, -24f, 405f, 405f);
            loginCode.raycastTarget = false;
            qrLoginHost.gameObject.SetActive(false);

            loginPanel.SetAsLastSibling();
            loginPanel.gameObject.SetActive(false);

            sidebarBackdrop = CatalogWidgets.Rect(root, "侧栏管理遮罩");
            CatalogWidgets.Stretch(sidebarBackdrop);
            var sbBackdropImg = CatalogWidgets.Surface(sidebarBackdrop, new Color(0f, 0f, 0f, 0.48f), true, null);
            var sbBackdropBtn = CatalogWidgets.AttachButton(sidebarBackdrop, sbBackdropImg);
            sbBackdropBtn.onClick.AddListener(CloseSidebarManager);
            sidebarBackdrop.SetAsLastSibling();
            sidebarBackdrop.gameObject.SetActive(false);

            sidebarPanel = CatalogWidgets.Rect(root, "自定义侧栏面板");
            Place(sidebarPanel, 0f, 4f, 980f, 790f);
            CatalogWidgets.MenuSurface(sidebarPanel, appearance);
            sidebarGroup = sidebarPanel.gameObject.AddComponent<CanvasGroup>();
            var sbHeading = CatalogWidgets.PanelText(sidebarPanel, "SidebarTitle",
                "自定义左侧导航栏（内容源与工具系统分区显示，支持调序与显隐）", 20f, appearance.ink);
            Place(sbHeading.rectTransform, -70f, 354f, 780f, 42f);
            var sbClose = CatalogWidgets.PillButton(sidebarPanel, "关闭", CloseSidebarManager, appearance, false, false, 18f);
            sbClose.name = "CloseSidebarManager";
            Place((RectTransform)sbClose.transform, 412f, 354f, 116f, 44f);
            sidebarListRoot = CatalogWidgets.Rect(sidebarPanel, "SidebarRows");
            CatalogWidgets.Stretch(sidebarListRoot);
            sidebarPanel.SetAsLastSibling();
            sidebarPanel.gameObject.SetActive(false);

            TMP_Text Label(string id, string caption, float x, float y, float width)
            {
                var label = CatalogWidgets.PanelText(root, id, caption, LabelFontSize, Color.white);
                Place(label.rectTransform, x, y, width, 44f);
                return label;
            }

            TMP_InputField Field(string id, string caption, float y, bool secret, string placeholder)
            {
                Label(id + "Label", caption, -650f, y, 500f);
                var field = CatalogWidgets.Input(root, "", caption, appearance, null);
                field.name = id;
                foreach (var icon in field.GetComponentsInChildren<Button>(true)) icon.gameObject.SetActive(false);
                Place((RectTransform)field.transform, 404f, y, 840f, Mathf.Min(52f, appearance.searchSize.y));
                field.contentType = secret ? TMP_InputField.ContentType.Password : TMP_InputField.ContentType.Standard;
                field.lineType = TMP_InputField.LineType.SingleLine;
                field.keyboardType = TouchScreenKeyboardType.Default;
                field.shouldHideSoftKeyboard = false;
                field.richText = false;
                field.textComponent.richText = false;
                field.pointSize = LabelFontSize;
                field.SetTextWithoutNotify("");
                if (field.placeholder is TMP_Text hint) hint.text = placeholder;
                return field;
            }

            Button ActionButton(string id, string caption, float x, float width, UnityEngine.Events.UnityAction action)
            {
                var button = CatalogWidgets.PillButton(root, caption, () => action(), appearance, false, false, ControlFontSize);
                button.name = id;
                Place((RectTransform)button.transform, x, 88f, width, 44f);
                return button;
            }
        }

        static void Place(RectTransform rect, float x, float y, float width, float height)
        {
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
            rect.localScale = Vector3.one;
            rect.anchoredPosition3D = new Vector3(x, y, 0f);
            rect.sizeDelta = new Vector2(width, height);
        }

        const string CameraDeniedHint = "未获摄像头权限，可在系统设置中开启，当前使用深色磨砂回退";
#if ABPLAYER_PICO
        const string CameraUnavailableHint = "相机暂不可用，已回退到深色磨砂。";
#endif

        void RefreshPermissionControl()
        {
#if ABPLAYER_PICO
            if (inputPermissionButton)
            {
                bool needHand = !PicoGazePinch.HandGranted;
                bool needEye = PicoGazePinch.NeedsEyePermission;
                inputPermissionButton.gameObject.SetActive(needHand || needEye);
                var label = inputPermissionButton.GetComponentInChildren<TMP_Text>(true);
                if (label) label.text = needHand && needEye ? "授权手势与眼动" : needEye ? "授权眼动追踪" : "授权手势定位";
            }
#endif
            if (cameraPermissionButton)
#if ABPLAYER_PICO
            {
                cameraPermissionButton.gameObject.SetActive(PassthroughCameraCaptureManager.Offered);
                cameraPermissionButton.interactable = !PassthroughCameraCaptureManager.RequestPending;
                bool enabled = PassthroughCameraCaptureManager.CanUseCameras && !PassthroughCameraCaptureManager.CameraFailed;
                CatalogWidgets.SetPillSelected(cameraPermissionButton, enabled);
                var label = cameraPermissionButton.GetComponentInChildren<TMP_Text>(true);
                if (label) label.text = PassthroughCameraCaptureManager.CameraFailed ? "重试相机（毛玻璃）" :
                    enabled ? "关闭相机（毛玻璃）" : "开启相机（毛玻璃）";
            }
            if (status && status.text == CameraUnavailableHint) status.text = "";
            if (status && PassthroughCameraCaptureManager.CameraFailed && string.IsNullOrEmpty(status.text))
                status.text = CameraUnavailableHint;
#else
                cameraPermissionButton.gameObject.SetActive(PassthroughCameraCaptureManager.NeedsPermission);
#endif
            if (!status) return;
            if (PassthroughCameraCaptureManager.LastRequestDenied)
            {
                if (string.IsNullOrEmpty(status.text) || status.text == CameraDeniedHint)
                    status.text = CameraDeniedHint;
            }
            else if (status.text == CameraDeniedHint)
                status.text = "";
        }

        void UpdateTokenHint()
        {
            if (accessToken.placeholder is TMP_Text hint)
                hint.text = Store?.HasTokenFor(avm.text) == true ? "已保存令牌，输入新值可替换" : "输入访问令牌";
        }

        void SaveConnections()
        {
            var store = Store;
            if (store == null) return;
            if (store.TrySave(avm.text, spatial.text, accessToken.text, out string message))
            {
                PlayerApp.GetNetworkManager().ApplyConnectionSettings();
                avm.SetTextWithoutNotify(store.AvmOrigin);
                spatial.SetTextWithoutNotify(store.SpatialOrigin);
                accessToken.SetTextWithoutNotify("");
                UpdateTokenHint();
            }
            status.text = message;
        }

        void ClearToken()
        {
            if (Store?.ClearToken() != true)
            {
                status.text = "访问令牌清除失败，请重试";
                return;
            }
            PlayerApp.GetNetworkManager()?.ApplyConnectionSettings();
            accessToken.SetTextWithoutNotify("");
            UpdateTokenHint();
            status.text = "访问令牌已清除";
        }

        void ToggleAvmLibrary()
        {
            var net = PlayerApp.GetNetworkManager();
            if (!net) return;
            Haptics.Click();
            bool next = !net.Connections.AvmEnabled;
            net.SetAvmEnabled(next);
            RefreshAvmToggle();
            if (status) status.text = next ? "已开启 AVM 片匣入口" : "已隐藏 AVM 片匣入口（PC 文件夹与 PC 3D 仍可正常使用）";
        }

        void RefreshAvmToggle()
        {
            if (showAvmLibraryButton)
            {
                bool enabled = Store == null || Store.AvmEnabled;
                CatalogWidgets.SetPillSelected(showAvmLibraryButton, enabled);
                var lbl = showAvmLibraryButton.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.text = enabled ? "显示 AVM 片匣：开" : "显示 AVM 片匣：关";
            }
            RefreshRemoteSidebarToggles();
        }

        void ToggleCloudDrive()
        {
            var net = PlayerApp.GetNetworkManager();
            if (!net) return;
            Haptics.Click();
            bool next = !net.Connections.CloudDriveEnabled;
            net.SetCloudDriveEnabled(next);
            RefreshRemoteSidebarToggles();
            if (status) status.text = next ? "已开启网盘侧栏入口" : "已隐藏网盘侧栏入口（已保存连接与凭据不会删除）";
        }

        void ToggleEmby()
        {
            var net = PlayerApp.GetNetworkManager();
            if (!net) return;
            Haptics.Click();
            bool next = !net.Connections.EmbyEnabled;
            net.SetEmbyEnabled(next);
            RefreshRemoteSidebarToggles();
            if (status) status.text = next ? "已开启 Emby 侧栏入口" : "已隐藏 Emby 侧栏入口（已保存服务器与凭据不会删除）";
        }

        void RefreshRemoteSidebarToggles()
        {
            if (showCloudDriveButton)
            {
                bool on = Store == null || Store.CloudDriveEnabled;
                CatalogWidgets.SetPillSelected(showCloudDriveButton, on);
                var lbl = showCloudDriveButton.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.text = on ? "显示网盘：开" : "显示网盘：关";
            }
            if (showEmbyButton)
            {
                bool on = Store == null || Store.EmbyEnabled;
                CatalogWidgets.SetPillSelected(showEmbyButton, on);
                var lbl = showEmbyButton.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.text = on ? "显示 Emby：开" : "显示 Emby：关";
            }
            if (manageSidebarButton)
            {
                bool customized = Store != null && Store.HasCustomRailConfig;
                CatalogWidgets.SetPillSelected(manageSidebarButton, customized);
            }
            if (sidebarPanel && sidebarPanel.gameObject.activeSelf)
                RebuildSidebarManagerRows();
        }

        static string RailRouteLabel(string route) => route switch
        {
            "bilibili" => "B站",
            "folders" or "pc_folder" => "PC 文件夹 / 头显本地",
            "local" => "AVM 片匣",
            "cloud_drive" => "网盘",
            "emby" => "Emby",
            "ext_source" => "第三方源",
            "lounge" => "漫听空间",
            "browser" => "网页浏览器",
            "tasks" => "任务（连接 PC 3D 时）",
            "settings" => "设置（固定常驻）",
            _ => route
        };

        void OpenSidebarManager()
        {
            CloseLogin();
            Haptics.Click();
            if (!sidebarPanel || !sidebarBackdrop) return;
            RebuildSidebarManagerRows();
            sidebarBackdrop.gameObject.SetActive(true);
            bool wasActive = sidebarPanel.gameObject.activeSelf;
            sidebarPanel.gameObject.SetActive(true);
            if (!wasActive && sidebarGroup)
            {
                sidebarGroup.alpha = 0f;
                sidebarFade.PlaySmooth(this, 0.14f, t => { if (sidebarGroup) sidebarGroup.alpha = t; });
            }
        }

        void CloseSidebarManager()
        {
            if (sidebarBackdrop) sidebarBackdrop.gameObject.SetActive(false);
            if (sidebarPanel) sidebarPanel.gameObject.SetActive(false);
        }

        void RebuildSidebarManagerRows()
        {
            if (!sidebarListRoot) return;
            CatalogWidgets.Clear(sidebarListRoot);
            var net = PlayerApp.GetNetworkManager();
            var store = Store;
            if (!net || store == null) return;
            var appearance = CatalogAppearance.Active;

            var ordered = CatalogRailRules.ResolveOrderedRoutes(store.GetRailOrder());
            var contentRoutes = new System.Collections.Generic.List<string>();
            var systemRoutes = new System.Collections.Generic.List<string>();
            for (int i = 0; i < ordered.Count; i++)
            {
                if (CatalogRailRules.IsContentRoute(ordered[i])) contentRoutes.Add(ordered[i]);
                else systemRoutes.Add(ordered[i]);
            }

            int enabledContentCount = 0;
            for (int i = 0; i < contentRoutes.Count; i++)
                if (store.IsRailRouteEnabled(contentRoutes[i])) enabledContentCount++;

            float y = 294f;
            const float rowStep = 54f;

            var sec1 = CatalogWidgets.PanelText(sidebarListRoot, "SecContent", "内容源分区（上半区）", 17.5f, appearance.muted);
            Place(sec1.rectTransform, -310f, y, 300f, 30f);
            y -= 38f;

            void RenderRow(string route, int idxInGroup, int groupMovableCount)
            {
                bool canHide = CatalogRailRules.CanHideRoute(route);
                bool enabled = store.IsRailRouteEnabled(route);
                string title = RailRouteLabel(route) + (enabled ? "" : "  （已隐藏）");
                var nameTxt = CatalogWidgets.PanelText(sidebarListRoot, "Lbl_" + route, title, 18.5f,
                    enabled ? appearance.ink : appearance.muted);
                Place(nameTxt.rectTransform, -240f, y, 420f, 42f);

                if (canHide)
                {
                    if (idxInGroup > 0)
                    {
                        if (groupMovableCount > 2)
                        {
                            var topBtn = CatalogWidgets.PillButton(sidebarListRoot, "置顶", () =>
                            {
                                Haptics.Click();
                                net.SetRailOrder(CatalogRailRules.MoveRouteInGroup(store.GetRailOrder(), route, 0));
                                RefreshAvmToggle();
                            }, appearance, false, false, 17f);
                            Place((RectTransform)topBtn.transform, 52f, y, 86f, 42f);
                        }
                        var upBtn = CatalogWidgets.PillButton(sidebarListRoot, "上移", () =>
                        {
                            Haptics.Click();
                            net.SetRailOrder(CatalogRailRules.MoveRouteInGroup(store.GetRailOrder(), route, idxInGroup - 1));
                            RefreshAvmToggle();
                        }, appearance, false, false, 17f);
                        Place((RectTransform)upBtn.transform, 148f, y, 86f, 42f);
                    }
                    if (idxInGroup + 1 < groupMovableCount)
                    {
                        var downBtn = CatalogWidgets.PillButton(sidebarListRoot, "下移", () =>
                        {
                            Haptics.Click();
                            net.SetRailOrder(CatalogRailRules.MoveRouteInGroup(store.GetRailOrder(), route, idxInGroup + 1));
                            RefreshAvmToggle();
                        }, appearance, false, false, 17f);
                        Place((RectTransform)downBtn.transform, 244f, y, 86f, 42f);
                    }

                    var toggleBtn = CatalogWidgets.PillButton(sidebarListRoot, enabled ? "显示：开" : "已隐藏", () =>
                    {
                        Haptics.Click();
                        if (enabled && CatalogRailRules.IsContentRoute(route) && enabledContentCount <= 1)
                        {
                            if (status) status.text = "至少需要保留 1 个开启的内容源入口";
                            return;
                        }
                        net.SetRailRouteEnabled(route, !enabled);
                        RefreshAvmToggle();
                    }, appearance, enabled, false, 17f);
                    Place((RectTransform)toggleBtn.transform, 376f, y, 148f, 42f);
                }
                y -= rowStep;
            }

            for (int i = 0; i < contentRoutes.Count; i++)
                RenderRow(contentRoutes[i], i, contentRoutes.Count);

            var div = CatalogWidgets.Rect(sidebarListRoot, "SidebarPopupDivider");
            Place(div, 0f, y + 18f, 900f, 2f);
            var divImg = div.gameObject.AddComponent<Image>();
            divImg.color = new Color(1f, 1f, 1f, 0.16f);
            divImg.raycastTarget = false;

            var sec2 = CatalogWidgets.PanelText(sidebarListRoot, "SecSystem", "工具与系统分区（分隔线下方）", 17.5f, appearance.muted);
            Place(sec2.rectTransform, -310f, y - 4f, 320f, 30f);
            y -= 42f;

            int movableSystemCount = 0;
            for (int i = 0; i < systemRoutes.Count; i++)
                if (CatalogRailRules.CanHideRoute(systemRoutes[i])) movableSystemCount++;

            for (int i = 0; i < systemRoutes.Count; i++)
                RenderRow(systemRoutes[i], i, movableSystemCount);

            if (store.HasCustomRailConfig)
            {
                var resetBtn = CatalogWidgets.PillButton(sidebarListRoot, "恢复默认侧栏", () =>
                {
                    Haptics.Click();
                    net.ResetRailCustomization();
                    RefreshAvmToggle();
                    if (status) status.text = "已恢复默认左侧导航栏顺序与显示";
                }, appearance, false, false, 18f);
                resetBtn.name = "ResetSidebarDefaults";
                Place((RectTransform)resetBtn.transform, -338f, -346f, 210f, 44f);
            }
        }

#if ABPLAYER_PICO
        void ToggleHomeGrid()
        {
            var home = CatalogHomeView.Instance;
            if (!home) return;
            Haptics.Click();
            home.SetFiveByFive(!home.FiveByFive);
            RefreshHomeGrid();
            if (status) status.text = home.FiveByFive
                ? "主页横版视频每屏显示 5 列 4 行（20 张）。竖版、文件夹和专用片库保持原布局。"
                : "已恢复主页默认三列布局。";
        }

        void RefreshHomeGrid()
        {
            if (!homeGridButton) return;
            bool compact = CatalogHomeView.Instance && CatalogHomeView.Instance.FiveByFive;
            CatalogWidgets.SetPillSelected(homeGridButton, compact);
            var label = homeGridButton.GetComponentInChildren<TMP_Text>(true);
            if (label) label.text = compact ? "主页 5×4：开" : "主页 5×4：关";
        }

        internal static void TogglePicoUiFlip()
        {
            Haptics.Click();
            PicoUiOrientation.Toggle();
            if (Instance) Instance.RefreshPicoUiFlip();
        }

        void RefreshPicoUiFlip()
        {
            if (!picoFlipButton) return;
            bool enabled = PicoUiOrientation.FlipY;
            CatalogWidgets.SetPillSelected(picoFlipButton, enabled);
            var label = picoFlipButton.GetComponentInChildren<TMP_Text>(true);
            if (label) label.text = enabled ? "界面上下翻转：开" : "界面上下翻转：关";
            if (!picoSurfaceFlipButton) return;
            enabled = PicoUiOrientation.SurfaceFlipY;
            CatalogWidgets.SetPillSelected(picoSurfaceFlipButton, enabled);
            label = picoSurfaceFlipButton.GetComponentInChildren<TMP_Text>(true);
            if (label) label.text = enabled ? "视频与网页上下翻转：开" : "视频与网页上下翻转：关";
        }
#endif

        string ResolveSettingsPartSwitchScope()
        {
            var mgr = PlayerApp.GetVideoPlayerManager();
            if (mgr && mgr.CurrentPlayingFeed != null)
                return mgr.CurrentPartSwitchScope;
            return TaskPlaylistRules.GlobalPartSwitchScope;
        }

        void TogglePreferPartSwitch()
        {
            Haptics.Click();
            string scope = ResolveSettingsPartSwitchScope();
            bool next = !VideoPlayerManager.GetPreferPartSwitchForScope(scope);
            VideoPlayerManager.SetPreferPartSwitchForScope(scope, next);
            RefreshPreferPartSwitchToggle();
            if (!status) return;
            if (scope == TaskPlaylistRules.GlobalPartSwitchScope)
            {
                status.text = next
                    ? "默认多集切集：优先分集内（各分区可在播放页选集弹窗单独记忆）。"
                    : "默认多集切集：直接切列表下一部（各分区可在播放页选集弹窗单独记忆）。";
            }
            else
            {
                string scopeLabel = TaskPlaylistRules.ResolvePartSwitchScopeLabel(scope);
                status.text = next
                    ? $"已为「{scopeLabel}」记住：多集滑动/下一个优先在分集内切换。"
                    : $"已为「{scopeLabel}」记住：多集滑动/下一个直接切列表下一部。";
            }
        }

        void RefreshPreferPartSwitchToggle()
        {
            if (!preferPartSwitchButton) return;
            string scope = ResolveSettingsPartSwitchScope();
            bool enabled = VideoPlayerManager.GetPreferPartSwitchForScope(scope);
            CatalogWidgets.SetPillSelected(preferPartSwitchButton, enabled);
            var label = preferPartSwitchButton.GetComponentInChildren<TMP_Text>(true);
            if (!label) return;
            if (scope == TaskPlaylistRules.GlobalPartSwitchScope)
                label.text = enabled ? "多集切分集：开" : "多集切分集：关";
            else
            {
                string scopeLabel = TaskPlaylistRules.ResolvePartSwitchScopeLabel(scope);
                label.text = enabled ? $"{scopeLabel}切分集：开" : $"{scopeLabel}切分集：关";
            }
        }

        void ToggleBilibiliOverseas()
        {
            Haptics.Click();
            BilibiliPlaybackSettings.OverseasCompatibility = !BilibiliPlaybackSettings.OverseasCompatibility;
            RefreshBilibiliOverseasToggle();
            if (status) status.text = BilibiliPlaybackSettings.OverseasCompatibility
                ? "已开启 B站海外兼容模式，适用于能看封面但视频无法播放的情况。下次打开视频时生效。"
                : "已关闭 B站海外兼容模式，下次打开 B站视频时恢复默认播放方式。";
        }

        void RefreshBilibiliOverseasToggle()
        {
            if (!bilibiliOverseasButton) return;
            bool enabled = BilibiliPlaybackSettings.OverseasCompatibility;
            CatalogWidgets.SetPillSelected(bilibiliOverseasButton, enabled);
            var label = bilibiliOverseasButton.GetComponentInChildren<TMP_Text>(true);
            if (label) label.text = enabled ? "B站海外兼容模式：开" : "B站海外兼容模式：关";
        }

        void ToggleGlobalGestures()
        {
            Haptics.Click();
            bool next = !GlobalHandGestures.Enabled;
            GlobalHandGestures.Enabled = next;
            if (!next) ABPlayer.Interaction.CommonData.GetInputDetector()?.ResetGlobalGestures();
            RefreshGlobalGesturesToggle();
            if (status) status.text = next
#if ABPLAYER_PICO
                ? "已开启全局手势。挥手返回，握拳调进度和音量。播放时竖拇指点赞，比 V 收藏，可在「手势练习」试做。"
#else
                ? "已开启全局手势：立掌左右挥手全局返回；播放时捏拳左右移快退/快进（松拳跳转），上下移微调机内音量。"
#endif
                : "已关闭全局手势，恢复仅播放页与漫画页挥手返回。";
        }

        void RefreshGlobalGesturesToggle()
        {
            if (!globalGesturesButton) return;
            bool enabled = GlobalHandGestures.Enabled;
            CatalogWidgets.SetPillSelected(globalGesturesButton, enabled);
            var label = globalGesturesButton.GetComponentInChildren<TMP_Text>(true);
            if (label) label.text = enabled ? "全局手势：开" : "全局手势：关";
        }
#if ABPLAYER_PICO
        void ToggleHideGazeCursor()
        {
            Haptics.Click();
            bool next = !PicoGazePinch.HideGazeCursor;
            PicoGazePinch.HideGazeCursor = next;
            RefreshHideGazeCursorToggle();
            if (status) status.text = next
                ? "已开启眼追隐藏光标白点：眼动凝视时隐藏白点（纯手追与手柄自动恢复）。"
                : "已关闭眼追隐藏光标白点：眼动凝视时也将显示光标白点。";
        }

        void RefreshHideGazeCursorToggle()
        {
            if (!hideGazeCursorButton) return;
            bool enabled = PicoGazePinch.HideGazeCursor;
            CatalogWidgets.SetPillSelected(hideGazeCursorButton, enabled);
            var label = hideGazeCursorButton.GetComponentInChildren<TMP_Text>(true);
            if (label) label.text = enabled ? "眼追隐藏光标白点：开" : "眼追隐藏光标白点：关";
        }
#endif

        void TogglePcAutoEnhance()
        {
            Haptics.Click();
            var enh = VideoEnhanceController.Instance;
            if (enh == null) return;
            bool next = !enh.AllowPcAutoEnhance;
            enh.SetAllowPcAutoEnhance(next, persist: true);
            RefreshEnhanceToggles();
            if (status) status.text = next
                ? "已开启 PC 自动画质增强：播放电脑本地/AVM 视频时将原片秒开并在后台无感热切 AI 增强流。"
                : "已关闭 PC 自动画质增强：仅使用头显端侧超分与刷新率匹配，不走 PC 实时流。";
        }

        void ToggleCinemaRefreshMatch()
        {
            Haptics.Click();
            var enh = VideoEnhanceController.Instance;
            if (enh == null) return;
            bool next = !enh.CinemaRefreshMatchEnabled;
            enh.SetCinemaRefreshMatch(next, persist: true);
            RefreshEnhanceToggles();
            if (status) status.text = next
                ? "已开启影院刷新率匹配（实验）：长片 24fps 播放时优先切 96Hz（回退 72Hz），切频瞬间可能有短暂微闪。"
                : "已关闭影院刷新率匹配，屏幕保持 90Hz 稳定输出。";
        }

        void RefreshEnhanceToggles()
        {
            var enh = VideoEnhanceController.Instance;
            if (pcAutoEnhanceButton)
            {
                bool on = enh == null || enh.AllowPcAutoEnhance;
                CatalogWidgets.SetPillSelected(pcAutoEnhanceButton, on);
                var label = pcAutoEnhanceButton.GetComponentInChildren<TMP_Text>(true);
                if (label) label.text = on ? "PC 自动画质增强：开" : "PC 自动画质增强：关";
            }
            if (cinemaRefreshMatchButton)
            {
                bool on = enh != null && enh.CinemaRefreshMatchEnabled;
                CatalogWidgets.SetPillSelected(cinemaRefreshMatchButton, on);
                var label = cinemaRefreshMatchButton.GetComponentInChildren<TMP_Text>(true);
                if (label) label.text = on ? "影院刷新率匹配：开" : "影院刷新率匹配：关";
            }
        }

        void OnCapabilitiesChanged(ServiceCapabilitySnapshot _) => RefreshServiceAndAccountStatus();

        static string FormatServiceState(ServiceAvailability state) => state switch
        {
            ServiceAvailability.Online => "在线",
            ServiceAvailability.Probing => "连接中…",
            ServiceAvailability.Offline => "离线（自动退避重连）",
            _ => "未配置（可选）"
        };

        void RefreshServiceAndAccountStatus()
        {
            var caps = PlayerApp.GetNetworkManager()?.Catalog?.Capabilities;
            if (caps == null) return;
            RefreshAvmToggle();
            if (serviceSummary)
            {
                string biliDesc = caps.BilibiliLoggedIn
                    ? ("已登录 " + (string.IsNullOrEmpty(caps.BilibiliUserName) ? $"UID {caps.BilibiliMid}" : caps.BilibiliUserName))
                    : "游客模式（登录可看动态/收藏/高画质）";
                string avmState = FormatServiceState(caps.AvmStatus) + (caps.IsAvmConfigured && !caps.AvmEnabled ? "（入口已隐藏）" : "");
                serviceSummary.text = $"AVM 片匣：{avmState}   ·   PC 3D 转换：{FormatServiceState(caps.SpatialStatus)}   ·   B站：{biliDesc}";
            }
            if (logoutBilibiliButton)
                logoutBilibiliButton.gameObject.SetActive(caps.BilibiliLoggedIn);
            if (loginBilibiliButton)
            {
                var lbl = loginBilibiliButton.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.text = caps.BilibiliLoggedIn ? "切换 B站账号" : "B站登录";
            }
        }

        void LogoutBilibili()
        {
            CloseLogin();
            var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bili == null) return;
            bili.Logout();
            if (status) status.text = "已退出 B站账号";
        }

        public bool DismissModal()
        {
            if (sidebarPanel && sidebarPanel.gameObject.activeSelf)
            {
                CloseSidebarManager();
                return true;
            }
            if (!loginPanel || !loginPanel.gameObject.activeSelf) return false;
            CloseLogin();
            return true;
        }

        void HideLoginModal(bool clearStatus)
        {
            loginFade.Stop(this);
            CloseNativeWebLogin(wipeCookies: true);
            if (webLoginInput)
            {
                if (webLoginInput.isFocused) webLoginInput.DeactivateInputField();
                syncingWebInput = true;
                webLoginInput.SetTextWithoutNotify("");
                syncingWebInput = false;
            }
            if (!loginCode) return;
            if (clearStatus && loginPanel && loginPanel.gameObject.activeSelf && status) status.text = "";
            if (loginBackdrop) loginBackdrop.gameObject.SetActive(false);
            if (loginPanel) loginPanel.gameObject.SetActive(false);
            if (loginCode.texture) Destroy(loginCode.texture);
            loginCode.texture = null;
            if (webLoginTexture)
            {
                if (webLoginImage) webLoginImage.texture = null;
                Destroy(webLoginTexture);
                webLoginTexture = null;
            }
        }

        void CloseLogin()
        {
            PlayerApp.GetNetworkManager()?.Catalog?.Bilibili?.CancelPendingAuthRequests();
            if (login != null) StopCoroutine(login);
            login = null;
            HideLoginModal(clearStatus: true);
        }

        void StartLogin()
        {
            bool defaultQr = true;
#if UNITY_ANDROID && !UNITY_EDITOR
            defaultQr = false;
#endif
            SwitchLoginTab(qrMode: defaultQr, forceRestart: true);
        }

        void SwitchLoginTab(bool qrMode, bool forceRestart = false)
        {
            if (!forceRestart && loginPanel && loginPanel.gameObject.activeSelf && useQrLoginTab == qrMode)
                return;
            PlayerApp.GetNetworkManager()?.Catalog?.Bilibili?.CancelPendingAuthRequests();
            if (login != null) StopCoroutine(login);
            login = null;
            CloseNativeWebLogin(wipeCookies: true);

            useQrLoginTab = qrMode;
            if (webModeTabButton) CatalogWidgets.SetPillSelected(webModeTabButton, !qrMode);
            if (qrModeTabButton) CatalogWidgets.SetPillSelected(qrModeTabButton, qrMode);
            if (webLoginHost) webLoginHost.gameObject.SetActive(!qrMode);
            if (qrLoginHost) qrLoginHost.gameObject.SetActive(qrMode);

            if (loginBackdrop) loginBackdrop.gameObject.SetActive(true);
            if (loginPanel)
            {
                bool wasActive = loginPanel.gameObject.activeSelf;
                loginPanel.gameObject.SetActive(true);
                if (!wasActive && loginGroup)
                {
                    loginGroup.alpha = 0f;
                    loginFade.PlaySmooth(this, 0.14f, t => { if (loginGroup) loginGroup.alpha = t; });
                }
            }

            login = StartCoroutine(qrMode ? QrLoginRoutine() : WebLoginRoutine());
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        AndroidJavaClass GetWebBridge() =>
            biliWebBridgeClass ??= new AndroidJavaClass("com.abplayer.xr.BiliWebLoginBridge");
#endif

        void CloseNativeWebLogin(bool wipeCookies)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try { GetWebBridge().CallStatic("close", wipeCookies); }
            catch { }
#endif
        }

        void DeactivateWebKeyboardInput()
        {
            if (!webLoginInput) return;
            if (webLoginInput.isFocused)
                webLoginInput.DeactivateInputField();
            var es = EventSystem.current;
            if (es != null && es.currentSelectedGameObject == webLoginInput.gameObject)
                es.SetSelectedGameObject(null);
        }

        void ReloadWebLoginPage()
        {
            Haptics.Click();
            DeactivateWebKeyboardInput();
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                GetWebBridge().CallStatic("reload");
                if (loginHint) loginHint.text = "正在刷新 B站登录页面…";
            }
            catch { }
#endif
        }

        void OnWebKeyboardInputChanged(string text)
        {
            if (syncingWebInput || useQrLoginTab || !webLoginInput || !webLoginInput.isFocused) return;
#if UNITY_ANDROID && !UNITY_EDITOR
            try { GetWebBridge().CallStatic("setFocusedInputValue", text ?? ""); }
            catch { }
#endif
        }

        void ForwardWebPointer(WebTouch action, PointerEventData eventData)
        {
            float u = 0, androidNormY = 0;
            // A terminal event must reach Android even if switching tabs has
            // already hidden the image, or the ray no longer hits its plane.
            if (action != WebTouch.Cancel)
            {
                var rt = webLoginImage ? webLoginImage.rectTransform : null;
                if (!useQrLoginTab && rt && eventData != null && rt.rect.width > 1f && rt.rect.height > 1f &&
                    RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, eventData.position,
                        eventData.pressEventCamera, out Vector2 localPt) && rt.rect.Contains(localPt))
                {
                    u = (localPt.x - rt.rect.xMin) / rt.rect.width;
                    androidNormY = 1f - (localPt.y - rt.rect.yMin) / rt.rect.height;
                }
                else if (action == WebTouch.Up || action == WebTouch.Move) action = WebTouch.Cancel;
                else return;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            try { GetWebBridge().CallStatic("dispatchTouch", (int)action, u, androidNormY); }
            catch { }
#endif
        }

        internal void ForwardWebScroll(float scrollDeltaY)
        {
            if (useQrLoginTab) return;
#if UNITY_ANDROID && !UNITY_EDITOR
            try { GetWebBridge().CallStatic("scrollBy", Mathf.RoundToInt(-scrollDeltaY * 42f)); }
            catch { }
#endif
        }

        System.Collections.IEnumerator WebLoginRoutine()
        {
            var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bili == null)
            {
                if (status) status.text = "B站客户端未就绪";
                login = null;
                yield break;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            lastWebFocusEpoch = 0;
            if (!webLoginTexture)
            {
                webLoginTexture = new Texture2D(680, 580, TextureFormat.RGB24, false)
                {
                    name = "BiliWebLoginFrame",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear
                };
            }
            if (webLoginImage) webLoginImage.texture = webLoginTexture;
            if (webLoginInput)
            {
                syncingWebInput = true;
                webLoginInput.contentType = TMP_InputField.ContentType.Standard;
                webLoginInput.SetTextWithoutNotify("");
                syncingWebInput = false;
            }
            loginHint.text = status.text = "正在加载 B站官方登录页（支持短信验证码 / 密码）…";
            yield return bili.EnsureVisitorCookies();
            var bridge = GetWebBridge();
            bridge.CallStatic("open", bili.GetVisitorCookieSeedHeader());

            float nextCookiePoll = Time.unscaledTime + 1.0f;
            string lastFailedCookieHeader = "";
            int sameCookieFailures = 0;
            bool pageShown = false;
            while (loginPanel && loginPanel.gameObject.activeSelf && !useQrLoginTab)
            {
                string jpegB64 = null;
                try { jpegB64 = bridge.CallStatic<string>("takeFrameJpegBase64"); }
                catch { }
                if (!string.IsNullOrEmpty(jpegB64) && webLoginTexture)
                {
                    byte[] jpeg = null;
                    try { jpeg = Convert.FromBase64String(jpegB64); }
                    catch { }
                    if (jpeg != null && jpeg.Length > 0)
                    {
                        ImageConversion.LoadImage(webLoginTexture, jpeg, false);
                        webLoginImage.SetMaterialDirty();
                        if (!pageShown)
                        {
                            pageShown = true;
                            loginHint.text = "点击网页输入框唤起头显键盘（短信验证码 / 密码直登）";
                        }
                    }
                }

                string focusJson = null;
                try { focusJson = bridge.CallStatic<string>("pollInputFocusJson"); }
                catch { }
                if (!string.IsNullOrEmpty(focusJson) && webLoginInput)
                {
                    try
                    {
                        var jobj = JObject.Parse(focusJson);
                        int epoch = (int?)jobj["epoch"] ?? 0;
                        if (epoch != lastWebFocusEpoch)
                        {
                            lastWebFocusEpoch = epoch;
                            string kind = ((string)jobj["kind"] ?? "focus").ToLowerInvariant();
                            if (kind == "blur")
                            {
                                DeactivateWebKeyboardInput();
                            }
                            else
                            {
                                string inputType = ((string)jobj["type"] ?? "text").ToLowerInvariant();
                                string ph = ((string)jobj["placeholder"] ?? "").Trim();
                                string curVal = (string)jobj["value"] ?? "";
                                syncingWebInput = true;
                                webLoginInput.contentType = inputType == "password"
                                    ? TMP_InputField.ContentType.Password
                                    : TMP_InputField.ContentType.Standard;
                                webLoginInput.keyboardType = (inputType == "tel" || inputType == "number")
                                    ? TouchScreenKeyboardType.PhonePad
                                    : TouchScreenKeyboardType.Default;
                                webLoginInput.SetTextWithoutNotify(curVal);
                                if (webLoginInput.placeholder is TMP_Text wph)
                                    wph.text = string.IsNullOrEmpty(ph) ? "正在输入网页字段…" : ("正在输入：" + ph);
                                webLoginInput.ForceLabelUpdate();
                                syncingWebInput = false;
                                webLoginInput.Select();
                                webLoginInput.ActivateInputField();
                            }
                        }
                    }
                    catch { }
                }

                if (Time.unscaledTime >= nextCookiePoll)
                {
                    nextCookiePoll = Time.unscaledTime + 0.85f;
                    string capturedCookies = null;
                    try { capturedCookies = bridge.CallStatic<string>("pollAuthCookies"); }
                    catch { }
                    if (!string.IsNullOrEmpty(capturedCookies))
                    {
                        if (capturedCookies == lastFailedCookieHeader && sameCookieFailures >= 3)
                        {
                            nextCookiePoll = Time.unscaledTime + 3.0f;
                        }
                        else
                        {
                            DeactivateWebKeyboardInput();
                            loginHint.text = status.text = "已获取登录凭据，正在校验账号…";
                            BilibiliQrPollResult verifyRes = null;
                            yield return bili.CompleteCookieHeaderLogin(capturedCookies, r => verifyRes = r);
                            if (verifyRes != null && verifyRes.LoggedIn)
                            {
                                status.text = string.IsNullOrEmpty(verifyRes.Message) ? "B站登录成功" : verifyRes.Message;
                                HideLoginModal(clearStatus: false);
                                login = null;
                                yield break;
                            }
                            if (capturedCookies == lastFailedCookieHeader)
                                sameCookieFailures++;
                            else
                            {
                                lastFailedCookieHeader = capturedCookies;
                                sameCookieFailures = 1;
                            }
                            nextCookiePoll = Time.unscaledTime + 2.2f;
                            loginHint.text = string.IsNullOrEmpty(verifyRes?.Message) ? "登录校验未通过，请重试" : verifyRes.Message;
                        }
                    }
                }
                yield return new WaitForSecondsRealtime(0.06f);
            }
#else
            loginHint.text = "内置网页登录需要 Android 头显，编辑器可切至二维码";
            yield break;
#endif
        }

        System.Collections.IEnumerator QrLoginRoutine()
        {
            var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bili == null)
            {
                status.text = "B站客户端未就绪";
                login = null;
                yield break;
            }
            loginHint.text = status.text = "正在直连 B站获取登录码…";
            BilibiliQrStartResult started = null;
            yield return bili.StartQrLogin(r => started = r);
            if (started == null || !started.Ok || string.IsNullOrEmpty(started.QrCodeKey) || string.IsNullOrEmpty(started.Url))
            {
                loginHint.text = status.text = string.IsNullOrEmpty(started?.Error) ? "登录码暂不可用，请重试" : started.Error;
                login = null;
                yield break;
            }
            if (loginCode.texture) Destroy(loginCode.texture);
            loginCode.texture = BilibiliLoginCode.Render(started.Url);
            if (!loginCode.texture) { loginHint.text = status.text = "登录码生成失败，请重新获取"; login = null; yield break; }
            loginHint.text = status.text = "请用哔哩哔哩客户端扫码（头显单人推荐切至左侧「短信 / 密码直登」）";
            int consecutiveErrors = 0;
            for (int i = 0; i < 90; i++)
            {
                yield return new WaitForSecondsRealtime(2);
                BilibiliQrPollResult polled = null;
                yield return bili.PollQrLogin(started.QrCodeKey, r => polled = r);
                if (polled == null || polled.Status == "error")
                {
                    if (++consecutiveErrors < 3) continue;
                    status.text = string.IsNullOrEmpty(polled?.Message) ? "登录状态读取失败，请重试" : polled.Message;
                    HideLoginModal(clearStatus: false);
                    login = null;
                    yield break;
                }
                consecutiveErrors = 0;
                if (polled.Status == "confirmed" && polled.LoggedIn)
                {
                    status.text = string.IsNullOrEmpty(polled.Message) ? "B站登录成功" : polled.Message;
                    HideLoginModal(clearStatus: false);
                    login = null;
                    yield break;
                }
                if (polled.Status == "expired" || polled.Status == "failed")
                {
                    status.text = string.IsNullOrEmpty(polled.Message) ? "登录码已过期，请重新获取" : polled.Message;
                    HideLoginModal(clearStatus: false);
                    login = null;
                    yield break;
                }
                if (polled.Status == "scanned")
                    loginHint.text = status.text = "已扫码，请在手机上确认";
            }
            HideLoginModal(clearStatus: false);
            status.text = "登录码已过期，请重新获取";
            login = null;
        }

        // Wire values for BiliWebLoginBridge.dispatchTouch.
        internal enum WebTouch { Down = 0, Move = 1, Up = 2, Cancel = 3 }

        internal sealed class WebLoginPointerSurface : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler, IPointerExitHandler, IScrollHandler
        {
            internal Action<WebTouch, PointerEventData> Touch;
            internal Action<float> Scroll;
            int? pointer;
            public void OnPointerDown(PointerEventData e)
            {
                if (pointer.HasValue) return;
                pointer = e.pointerId;
                Touch?.Invoke(WebTouch.Down, e);
            }
            public void OnDrag(PointerEventData e)
            {
                if (pointer == e.pointerId) Touch?.Invoke(WebTouch.Move, e);
            }
            public void OnPointerUp(PointerEventData e)
            {
                if (pointer != e.pointerId) return;
                pointer = null;
#if ABPLAYER_PICO
                if (PicoControllerRay.IsCancelling(e.pointerId))
                {
                    Touch?.Invoke(WebTouch.Cancel, e);
                    return;
                }
#endif
                Touch?.Invoke(WebTouch.Up, e);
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
                Touch?.Invoke(WebTouch.Cancel, null);
            }
            public void OnScroll(PointerEventData e) => Scroll?.Invoke(e.scrollDelta.y);
        }

        void OnVirtualEnvironmentChanged(VirtualEnvironmentDescriptor _) => RefreshAudioControls();

        void RefreshAudioControls()
        {
            if (audioModeButtons == null) return;
            int mode = SpatialAudioBridge.Mode;
            for (int i = 0; i < audioModeButtons.Length; i++)
                CatalogWidgets.SetPillSelected(audioModeButtons[i], AudioModes[i].mode == mode);
            int preset = SpatialAudioBridge.Preset;
            if (audioPresetButtons != null)
            {
                for (int i = 0; i < audioPresetButtons.Length; i++)
                    CatalogWidgets.SetPillSelected(audioPresetButtons[i], i == preset);
            }
            bool follow = SpatialAudioBridge.FollowSceneReverb;
            if (ambienceButton)
            {
                var ambLabel = ambienceButton.GetComponentInChildren<TMP_Text>(true);
                if (ambLabel) ambLabel.text = "环境声：" + SpatialAudioBridge.AmbienceLevelDisplayName;
                CatalogWidgets.SetPillSelected(ambienceButton, SpatialAudioBridge.AmbienceEnabled);
            }
            if (followSceneReverbButton)
                CatalogWidgets.SetPillSelected(followSceneReverbButton, follow);
            if (spatialEnvironmentButton)
            {
                var activeEnv = VirtualEnvironmentManager.Instance?.TargetDescriptor;
                string envName = activeEnv ? activeEnv.displayName : "透视空间";
                bool inVirtual = activeEnv && !activeEnv.isPassthrough;
                var label = spatialEnvironmentButton.GetComponentInChildren<TMP_Text>(true);
                if (label) label.text = "环境：" + envName;
                CatalogWidgets.SetPillSelected(spatialEnvironmentButton, inVirtual);
            }
            if (audioHint)
            {
                string modeDesc = mode switch
                {
                    SpatialAudioBridge.ModeAnchored => "转头时声源固定在巨幕位置",
                    SpatialAudioBridge.ModeSpatial => "虚拟声场随头部朝向保持正前方",
                    _ => "原声直出（零 HRTF 延迟）"
                };
                var env = SpatialAudioBridge.ActiveEnvironmentReverb;
                string reverbDesc = env.HasValue && follow
                    ? $"当前场景混响：{env.Value.Name}"
                    : follow ? "场景切换时将自动匹配环境混响" : "已固定使用上方音效预设混响";
                string ambienceDesc = SpatialAudioBridge.AmbienceEnabled
                    ? $"环境声：{SpatialAudioBridge.AmbienceLevelDisplayName}（选片和暂停时播放，起播自动减弱或静音）"
                    : "环境声已关闭";
                audioHint.text = modeDesc + " · " + reverbDesc + " · " + ambienceDesc;
            }
        }

        OnDeviceDepthController ResolveDepthController()
        {
            var player = MyVulkanSurfacePlugin.Instance;
            if (!player) return null;
            var ctrl = player.OnDeviceDepth ?? player.GetComponent<OnDeviceDepthController>();
            if (!ctrl) ctrl = player.gameObject.AddComponent<OnDeviceDepthController>();
            return ctrl;
        }

        void EnsureDepthSubscription()
        {
            var player = MyVulkanSurfacePlugin.Instance;
            if (!ReferenceEquals(subscribedPlayer, player))
            {
                if (subscribedPlayer) subscribedPlayer.OnDevice3DStateChanged -= RefreshDepthCalibrationControls;
                subscribedPlayer = player;
                if (subscribedPlayer) subscribedPlayer.OnDevice3DStateChanged += RefreshDepthCalibrationControls;
            }
            var ctrl = ResolveDepthController();
            if (ReferenceEquals(subscribedDepth, ctrl)) return;
            if (subscribedDepth) subscribedDepth.StateChanged -= RefreshDepthCalibrationControls;
            subscribedDepth = ctrl;
            if (subscribedDepth) subscribedDepth.StateChanged += RefreshDepthCalibrationControls;
        }

#if ABPLAYER_PICO
        void TogglePicoDepthEngine()
        {
            var player = MyVulkanSurfacePlugin.Instance;
            if (!player || !player.IsPicoMono2StereoAvailable) return;
            Haptics.Click();
            bool nextNative = !OnDeviceDepthController.PicoUseNativeMono2Stereo;
            player.SetPicoUseNativeMono2Stereo(nextNative);
            if (status)
            {
                status.text = nextNative
                    ? "优先使用原生 NPU，当前视频不支持时自动使用自带模型。"
                    : "已选用自带模型 ZipDepth，可调整对比度、边缘锐利度和滤镜。";
            }
            RefreshDepthCalibrationControls();
        }
#endif

        void SelectDepthPreset(OnDeviceDepthPreset preset)
        {
            EnsureDepthSubscription();
            if (!subscribedDepth) return;
            Haptics.Click();
            subscribedDepth.ApplyPreset(preset, persist: true);
            RefreshDepthCalibrationControls();
        }

        void ResetDepthCalibrationDefaults()
        {
            EnsureDepthSubscription();
            if (!subscribedDepth) return;
            Haptics.Click();
            subscribedDepth.ResetAllSettings(persist: true);
            RefreshDepthCalibrationControls();
        }

        void OpenDepthCalibrationDemo()
        {
            CloseLogin();
            Haptics.Click();
            var mgr = PlayerApp.GetVideoPlayerManager();
            if (mgr == null || !mgr.PlayDepthCalibrationDemo())
            {
                if (status) status.text = "未找到内置 3D 调校示例视频";
            }
        }

        void RefreshDepthCalibrationControls()
        {
            EnsureDepthSubscription();
            var player = MyVulkanSurfacePlugin.Instance;
            var ctrl = subscribedDepth;
#if ABPLAYER_PICO
            if (picoExtremeButton)
            {
                bool showExtreme = ctrl && ctrl.CanSelectPicoExtreme;
                picoExtremeButton.gameObject.SetActive(showExtreme);
                if (showExtreme) CatalogWidgets.SetPillSelected(picoExtremeButton, ctrl.PicoExtreme);
            }
            if (picoDepthEngineButton)
            {
                bool hasNative = player && player.IsPicoMono2StereoAvailable;
                picoDepthEngineButton.gameObject.SetActive(hasNative);
                if (hasNative)
                {
                    bool useNative = OnDeviceDepthController.PicoUseNativeMono2Stereo;
                    CatalogWidgets.SetPillSelected(picoDepthEngineButton, useNative);
                    var engineLabel = picoDepthEngineButton.GetComponentInChildren<TMP_Text>(true);
                    if (engineLabel) engineLabel.text = useNative ? "3D 引擎 · 优先原生 NPU" : "3D 引擎 · 自带模型";
                }
            }
#endif
            if (depthPresetButtons != null && ctrl)
            {
                for (int i = 0; i < depthPresetButtons.Length; i++)
                {
                    if (depthPresetButtons[i])
                        CatalogWidgets.SetPillSelected(depthPresetButtons[i], ctrl.MatchesPreset((OnDeviceDepthPreset)i));
                }
            }
            if (resetDepthCalibrationButton && ctrl)
                resetDepthCalibrationButton.interactable = !ctrl.IsAllDefaults;
            if (depthCalibrationSummary && ctrl)
            {
                bool nativeMono = player && player.UsesPicoMono2StereoMode;
                if (nativeMono)
                {
                    depthCalibrationSummary.text =
                        ctrl.PicoExtreme ? "极限 · 旧版最强视差，直线可能弯曲。选其他预设或调整强度即可退出。" :
                        $"{ctrl.ActivePresetSummaryLabel()}  ·  Space Pro 原生 NPU  ·  强度 {ctrl.StereoStrengthLabel}  ·  会聚 {Mathf.RoundToInt(ctrl.Convergence * 100f)}%（支持暂停刷新）";
                }
                else
                {
                    string engineTag = "";
#if ABPLAYER_PICO
                    if (player && player.IsPicoMono2StereoAvailable) engineTag = "自带模型  ·  ";
#endif
                    string switches =
                        $"滤镜 {(ctrl.DepthFilterEnabled ? "开" : "关")} · 平滑 {(ctrl.SmoothingEnabled ? "开" : "关")} · 边缘融合 {(ctrl.EdgeBlendEnabled ? "开" : "关")}";
                    depthCalibrationSummary.text =
                        $"当前：{ctrl.ActivePresetSummaryLabel()}  ·  {engineTag}强度 {ctrl.StereoStrength * 100f:0.00}%  ·  会聚 {Mathf.RoundToInt(ctrl.Convergence * 100f)}%  ·  对比度 {ctrl.DepthContrast:0.00}x  ·  自适应 {Mathf.RoundToInt(ctrl.AdaptiveContrast * 100f)}%  ·  {switches}";
                }
            }
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            CloseLogin();
            CloseSidebarManager();
            viewChanges?.Dispose();
            overlayChanges?.Dispose();
            if (subscribedPlayer) subscribedPlayer.OnDevice3DStateChanged -= RefreshDepthCalibrationControls;
            if (subscribedDepth) subscribedDepth.StateChanged -= RefreshDepthCalibrationControls;
            SpatialAudioBridge.Changed -= RefreshAudioControls;
            VirtualEnvironmentManager.EnvironmentChanged -= OnVirtualEnvironmentChanged;
            PassthroughCameraCaptureManager.PermissionChanged -= RefreshPermissionControl;
            VideoPlayerManager.PreferPartSwitchChanged -= RefreshPreferPartSwitchToggle;
#if ABPLAYER_PICO
            PicoGazePinch.PermissionsUpdated -= RefreshPermissionControl;
#endif
            var repo = PlayerApp.GetNetworkManager()?.Catalog;
            if (repo != null) repo.CapabilitiesChanged -= OnCapabilitiesChanged;
            if (settingsButton) settingsButton.onClick.RemoveListener(OpenSettings);
            if (backButton) backButton.onClick.RemoveListener(GoBack);
        }

        private void OpenSettings() => PlayerApp.GetViewModel()?.SwitchToSettingsView();
        private void GoBack()
        {
            if (DismissModal()) return;
            PlayerApp.GetViewModel()?.NavigateBack();
        }
    }
}
