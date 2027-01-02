#if ABPLAYER_PICO
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public partial class SettingsPanelView
    {
        // Reuse the same bound controls, including partially edited connection settings.
        // Login and sidebar modals are created afterwards, above all pages.
        void BuildPicoPages(RectTransform root, CatalogAppearance style, Button save, Button clear)
        {
            var tabs = new PicoUiTabs(root, style, 60, 228, 1800, 64, 24,
                "播放与画面", "声音与环境", "界面与手势", "兼容性和屏幕方向", "连接与账号", "手势练习", "豆包帮助"
#if ABPLAYER_FIELD_DEBUG
                , "开发调试"
#endif
            );
            var video = tabs[0];
            var space = tabs[1];
            var ui = tabs[2];
            var compatibility = tabs[3];
            var account = tabs[4];
            practicePage = tabs[5];
            var help = tabs[6];
            tabs.Changed = () => status.gameObject.SetActive(!help.gameObject.activeSelf && !practicePage.gameObject.activeSelf);
            BuildPractice(style);
            BuildDoubaoHelp(help, style);

            void Move(RectTransform page, Component control, float x, float y, float w, float h = 62)
            {
                if (!control) return;
                var rect = (RectTransform)control.transform;
                rect.SetParent(page, false);
                Place(rect, x, y, w, h);
            }
            void Row(RectTransform page, string id, string text, float y)
            {
                var label = PanelText(page, id, text, 24, style.ink);
                Place(label.rectTransform, -568, y, 312, 50);
            }
            void Caption(RectTransform page, string text, float y)
            {
                var label = PanelText(page, "Section hint", text, 20, style.muted);
                Place(label.rectTransform, 0, y, 1448, 34);
            }
            void Line(RectTransform page, string id, float y) => Move(page, root.Find(id), 0, y, 1448, 2);
            void LabelAt(RectTransform page, string id, float y) => Move(page, root.Find(id), -568, y, 312, 50);
            void Note(RectTransform page, TMP_Text text, float y)
            {
                Move(page, text, 0, y, 1448, 62);
                text.textWrappingMode = TextWrappingModes.Normal;
                text.overflowMode = TextOverflowModes.Ellipsis;
            }
            Note(root, status, -452);

            LabelAt(video, "VideoEnhanceLabel", 150);
            Move(video, pcAutoEnhanceButton, -130, 150, 396);
            Move(video, cinemaRefreshMatchButton, 312, 150, 448);
            Row(video, "Episode label", "播放控制", 52);
            Move(video, preferPartSwitchButton, -130, 52, 396);
            bool below = PlayerPrefs.GetInt(CatalogPlaybackTransition.BottomProgressKey, 0) == 1;
            Button progress = null;
            string ProgressLabel() => below ? "进度条放底部 · 开" : "进度条放底部 · 关";
            progress = PillButton(video, ProgressLabel(), () =>
            {
                Haptics.Click();
                below = !below;
                if (Application.isPlaying)
                {
                    PlayerPrefs.SetInt(CatalogPlaybackTransition.BottomProgressKey, below ? 1 : 0);
                    PlayerPrefs.Save();
                }
                CatalogHomeView.Instance?.Presentation?.SetBottomProgress(below);
                progress.GetComponentInChildren<TMP_Text>().text = ProgressLabel();
                SetPillSelected(progress, below);
            }, style, below, false, ControlFontSize);
            progress.name = "ToggleBottomProgress";
            Move(video, progress, 312, 52, 448);
            Caption(video, "追剧时打开「切分集」，滑一下就接着看下一集。进度条搬到下方，时间和循环按钮也跟着走。", -9);
            Line(video, "VideoEnhanceDivider", -46);
            LabelAt(video, "DepthCalibrationLabel", -104);
            for (int i = 0; i < depthPresetButtons.Length; i++)
                Move(video, depthPresetButtons[i], -238 + i * 198, -104, 180);
            Move(video, openDepthCalibrationButton, 394, -104, 252);
            Move(video, resetDepthCalibrationButton, 630, -104, 188);
            Note(video, depthCalibrationSummary, -185);
            Caption(video, "第一次看 3D？先选「舒适」，再用示例慢慢调。立体感不用拉满，给鼻尖留点空间。", -248);
            Caption(video, "画面有点糊，去「画质」试试超分。左右两幅画，去「格式」选左右 3D。", -304);
            picoDepthEngineButton = PillButton(video, "3D 引擎 · 优先原生 NPU",
                TogglePicoDepthEngine, style, OnDeviceDepthController.PicoUseNativeMono2Stereo, false, ControlFontSize);
            picoDepthEngineButton.name = "TogglePicoDepthEngine";
            Move(video, picoDepthEngineButton, 0, -373, 440);
            picoExtremeButton = PillButton(video, "极限", () =>
            {
                var depth = ResolveDepthController();
                if (!depth || !depth.CanSelectPicoExtreme) return;
                Haptics.Click();
                depth.SetPicoExtreme(!depth.PicoExtreme);
            }, style, false, false, ControlFontSize);
            picoExtremeButton.name = "SettingsDepthPreset_Extreme";
            Move(video, picoExtremeButton, 340, -373, 188);
            picoExtremeButton.gameObject.SetActive(false);

            LabelAt(space, "AudioModeLabel", 156);
            for (int i = 0; i < audioModeButtons.Length; i++)
                Move(space, audioModeButtons[i], -183 + i * 314, 156, 290);
            LabelAt(space, "AudioPresetLabel", 66);
            for (int i = 0; i < audioPresetButtons.Length; i++)
                Move(space, audioPresetButtons[i], -234 + i * 214, 66, 188);
            Note(space, audioHint, -6);
            Line(space, "AudioDivider", -54);
            LabelAt(space, "AudioReverbLabel", -114);
            Move(space, spatialEnvironmentButton, -136, -114, 384);
            Move(space, ambienceButton, 208, -114, 264);
            Move(space, followSceneReverbButton, 512, -114, 284);
            Row(space, "BrowsingLightLabel", "环境光线", -202);
            BuildBrowsingLightRow(space, style, -202);
            Caption(space, "「环境光线」仅在浏览片库时生效，默认 100% 还原原生场景色；播放时由顶栏「亮度」独立控制，互不影响。", -266);
            Caption(space, "「环境声」管风声雨声，「混响」管回音。对白像在浴室里？先关掉跟随场景混响试试。", -318);
            Caption(space, "想发会儿呆？点「环境」里的「只看风景」。在虚拟环境里打开「透视窗」，点「重绘窗」还能换位置。", -370);

            LabelAt(ui, "SidebarVisibilityLabel", 154);
            Move(ui, homeGridButton, -178, 154, 300);
            Move(ui, manageSidebarButton, 160, 154, 332);
            Row(ui, "Sources label", "内容入口", 58);
            Move(ui, showAvmLibraryButton, -163, 58, 330);
            Move(ui, showCloudDriveButton, 174, 58, 304);
            Move(ui, showEmbyButton, 498, 58, 304);
            Caption(ui, "侧栏太挤？把用不到的入口藏起来就行，片子还在。", -4);
            Line(ui, "DepthCalibrationDivider", -40);
            Row(ui, "Interaction label", "手势与视线", -98);
            Move(ui, globalGesturesButton, -162, -98, 332);
            Move(ui, hideGazeCursorButton, 216, -98, 384);
            Caption(ui, "想试试挥手、握拳、点赞和收藏？点上面的「手势练习」，放心比划，视频不会跑。", -164);
            Move(ui, cameraPermissionButton, -146, -254, 364);
            Move(ui, inputPermissionButton, 212, -254, 312);
            Caption(ui, "手势没反应时，请检查定位权限。实景毛玻璃需要单独开启相机权限。", -328);

            Row(compatibility, "Orientation label", "屏幕方向", 150);
            Move(compatibility, picoFlipButton, -136, 150, 384);
            Move(compatibility, picoSurfaceFlipButton, 288, 150, 416);
            Caption(compatibility, PicoDevice.IsFourSeries
                ? "界面和视频可以分别调整。只有视频或网页倒置时，点「视频与网页上下翻转」。"
                : "界面、平面视频和网页会一起上下翻转。画面方向正常时，保持当前设置即可。", 72);
            Caption(compatibility, "如果界面倒置后点不到按钮，可在片库按住右手柄摇杆 2 秒，再次翻转界面。", 16);

            void FieldAt(TMP_InputField field, float y)
            {
                LabelAt(account, field.name + "Label", y);
                Move(account, field, 198, y, 1052, 60);
            }
            FieldAt(avm, 172);
            FieldAt(spatial, 82);
            FieldAt(accessToken, -8);
            Move(account, save, -183, -100, 290);
            Move(account, clear, 110, -100, 250);
            Caption(account, "只看 B 站？上面三格可以跳过。连接电脑时再填，访问令牌像钥匙，截图前记得挡住。", -157);
            Row(account, "Bilibili label", "哔哩哔哩", -218);
            Move(account, loginBilibiliButton, -183, -218, 290);
            Move(account, logoutBilibiliButton, 78, -218, 192);
            Move(account, bilibiliOverseasButton, 444, -218, 396);
            Note(account, serviceSummary, -320);
            Caption(account, "要收藏或发评论，先登录 B 站。换头显前记得退出，免得别人替你追番。", -379);

#if ABPLAYER_FIELD_DEBUG && UNITY_ANDROID && !UNITY_EDITOR
            var debug = tabs[7];
            FieldDebug.PicoColourProbe.Attach(debug, style, status);
            Button sceneCompat = null;
            sceneCompat = PillButton(debug, "强制银幕兼容模式", () =>
            {
                Haptics.Click();
                bool useQuad = !MyVulkanSurfacePlugin.PreferSceneQuad;
                MyVulkanSurfacePlugin.PreferSceneQuad = useQuad;
                SetPillSelected(sceneCompat, !useQuad);
                status.text = useQuad ? "已恢复优先使用独立视频层" : "已强制使用场景贴图，重启后恢复默认";
            }, style, !MyVulkanSurfacePlugin.PreferSceneQuad, false, ControlFontSize);
            sceneCompat.name = "DebugForceSceneMesh";
            Move(debug, sceneCompat, -526, 140, 396);
            var export = PillButton(debug, "5 秒后导出 UI", () =>
            {
                CancelInvoke(nameof(ExportUi));
                Invoke(nameof(ExportUi), 5);
                status.text = "5 秒后导出控件层级，可切换到目标界面";
            }, style, false, false, ControlFontSize);
            Move(debug, export, -526, 22, 396);
            Caption(debug, "仅在本机生成 ui-tree.json，输入框和片库内容已隐藏。", -80);
#endif
        }

        RectTransform practicePage;
        TMP_Text practiceHint, practiceCount;
        readonly Image[] practiceCards = new Image[5];
        readonly RectTransform[] practiceBars = new RectTransform[5];
        readonly TMP_Text[] practiceLabels = new TMP_Text[5];
        readonly bool[] practiced = new bool[5];
        int completed;
        float showHintUntil;
        static readonly Color PracticeIdle = new(.07f, .11f, .18f, .64f);

        internal static bool Practicing(ViewModel vm) => vm && Instance && Instance.practicePage &&
            (vm.SettingsOverlayOpen.Value || vm.CurrentView.Value?.ViewType == ViewModel.PlayerViewType.Settings) &&
            Instance.practicePage.gameObject.activeInHierarchy;

        void BuildPractice(CatalogAppearance style)
        {
            TMP_Text Label(Transform parent, string text, float size, float x, float y, float w, Color color)
            {
                var label = PanelText(parent, "Instruction", text, size, color, true);
                Box(label.rectTransform, x, y, w, 40);
                return label;
            }
            Label(practicePage, "手势校准练习    ·    抬起一只手，放在视野中央。这里不会返回、改变播放或操作账号。", 24, 240, 321, 1440, style.ink);
            void Card(HandAction action, string title, string line1, string line2, Color accent)
            {
                int i = (int)action - 1;
                var card = Rect(practicePage, title);
                Box(card, 240 + i * 292, 389, 272, 356);
                practiceCards[i] = RoundedSurface(card, PracticeIdle, 30, false);
                var art = Rect(card, "Gesture");
                Box(art, 57, 16, 158, 158);
                var glyph = art.gameObject.AddComponent<PicoGestureGlyph>();
                glyph.raycastTarget = false;
                glyph.action = action;
                glyph.color = accent;
                Label(card, title, 27, 0, 182, 272, style.ink).fontStyle = FontStyles.Bold;
                Label(card, line1, 20, 0, 226, 272, style.muted);
                Label(card, line2, 20, 0, 254, 272, style.muted);
                practiceLabels[i] = Label(card, "", 18, 0, 298, 272, accent);
                var track = Rect(card, "Hold");
                Box(track, 36, 338, 200, 4);
                RoundedSurface(track, new Color(1, 1, 1, .12f), 2, false);
                var bar = practiceBars[i] = Rect(track, "Progress");
                Box(bar, 0, 0, 0, 4);
                RoundedSurface(bar, accent, 2, false);
            }
            var blue = new Color(.44f, .85f, 1f);
            Card(HandAction.Back, "挥手返回", "张开手掌，指尖朝上", "左右挥一个来回", blue);
            Card(HandAction.Seek, "调整进度", "握拳停一下，左右拖", "松拳跳转，回原点取消", blue);
            Card(HandAction.Volume, "调整音量", "握拳停一下，上下移", "向上调大，向下调小", blue);
            Card(HandAction.Like, "点赞", "四指收拢，拇指朝上", "稳住 0.65 秒", new Color(1, .46f, .57f));
            Card(HandAction.Collect, "收藏", "食指和中指张成 V", "其余收拢，稳住 0.65 秒", new Color(1, .8f, .32f));
            practiceHint = Label(practicePage, "", 25, 485, 794, 950, style.ink);
            practiceCount = Label(practicePage, "", 22, 240, 794, 238, blue);
            var reset = PillButton(practicePage, "重新练习", ResetPractice, style, false, false, 21);
            Box((RectTransform)reset.transform, 1450, 783, 230, 62);
            Label(practicePage, "练习只检查动作，不保存手型。播放时在「界面与手势」开启全局手势，防误触锁会暂停识别。", 20, 240, 881, 1440, style.muted);
            Label(practicePage, "B 站普通视频和抖音支持互动。手势只加不减，B 站收藏进默认夹，不会投币。其他视频按片源支持收藏。", 20, 240, 921, 1440, style.muted);
            ResetPractice();
        }

        void ResetPractice()
        {
            completed = 0;
            showHintUntil = 0;
            practiceCount.text = "已识别   0 / 5";
            for (int i = 0; i < practiceCards.Length; i++)
            {
                practiced[i] = false;
                practiceCards[i].color = PracticeIdle;
                practiceLabels[i].text = "等你试试";
                practiceBars[i].sizeDelta = new Vector2(0, 4);
            }
            UpdatePractice(false, false);
        }

        internal void UpdatePractice(bool tracked, bool centered)
        {
            if (Time.unscaledTime < showHintUntil) return;
            for (int i = 0; i < practiceCards.Length; i++)
                if (!practiced[i] && practiceBars[i].sizeDelta.x > 0)
                    practiceBars[i].sizeDelta = new Vector2(0, 4);
            practiceHint.text = completed == 5 ? "五个动作都试过了！点返回或切换到其他标签。" :
                !tracked ? "把手举到眼前。看不到手？放下手柄，检查手势定位权限。" :
                !centered ? "手再往视野中央靠一点，离脸约一臂以内。" : "看到手了，照任意一张图做动作吧。";
        }

        internal void ShowPracticeHint(string text)
        {
            practiceHint.text = text;
            showHintUntil = Time.unscaledTime + 1.2f;
        }

        internal void ReportGesture(HandAction action, float progress)
        {
            int i = (int)action - 1;
            bool first = !practiced[i];
            if (first) practiceBars[i].sizeDelta = new Vector2(200 * progress, 4);
            if (progress < 1)
            {
                practiceHint.text = action == HandAction.Like ? "拇指朝上，保持一下…" : "V 字手势，保持一下…";
                showHintUntil = Time.unscaledTime + .12f;
                return;
            }
            if (first)
            {
                practiced[i] = true;
                practiceCards[i].color = new Color(.055f, .32f, .28f, .84f);
                practiceLabels[i].text = "识别成功";
                practiceCount.text = $"已识别   {++completed} / 5";
            }
            if (first || Time.unscaledTime >= showHintUntil)
                ShowPracticeHint(practiceCards[i].name + "  ·  识别成功，松开手再试一个。");
        }

        static void BuildDoubaoHelp(RectTransform page, CatalogAppearance style)
        {
            var guide = PanelText(page, "Guide", "豆包，请根据 ABPlayer 当前画面引导用户。先弄清目标，每次只说下一步和按钮位置。等画面变化再继续，电脑端请用户反馈结果。", 22, style.ink, true);
            Box(guide.rectTransform, 60, 305, 1800, 44);

            void Column(float x, string title, string paths)
            {
                var heading = PanelText(page, "Heading", title, 23, style.ink);
                heading.fontStyle = FontStyles.Bold;
                Box(heading.rectTransform, x, 353, 576, 40);
                var body = PanelText(page, "Paths", paths, 18, style.ink);
                body.alignment = TextAlignmentOptions.TopLeft;
                Box(body.rectTransform, x, 404, 576, 563);
            }

            Column(60, "PICO 头显  ·  左侧栏与设置",
                "左栏 → 设置 → 点上方标签。本页文字仅供查阅。\n" +
                "播放与画面 → 进度条放底部 / 多集切分集\n" +
                "播放与画面 → PC 自动画质增强 / 影院刷新率匹配\n" +
                "播放与画面 → 端侧 2D→3D 视觉调校 → 进入示例调校\n" +
                "声音与环境 → 屏幕锚定 / 空间音效 / 原声透传\n" +
                "声音与环境 → 音效预设 / 环境 / 环境声 / 跟随场景混响 / 环境光线（仅浏览）\n" +
                "界面与手势 → 主页 5×4 / 自定义侧栏（显隐、排序）\n" +
                "界面与手势 → 显示 AVM 片匣 / 显示网盘 / 显示 Emby\n" +
                "界面与手势 → 全局手势 / 授权手势定位 / 眼追隐藏光标白点\n" +
                "界面与手势 → 毛玻璃权限。手势练习看图试做\n" +
                "兼容性和屏幕方向 → 界面上下翻转 / 视频与网页上下翻转（4 系列）\n" +
                "连接与账号 → B站登录 / 退出 B站 / B站海外兼容模式\n" +
                "连接与账号 → 片匣和 PC 3D 地址、令牌 → 保存连接设置\n" +
                "左栏 PC 文件夹 → 头显本地 / 最近播放，无需电脑\n" +
                "PC 文件夹 → 局域网 SMB → 管理 SMB → 扫描局域网 NAS\n" +
                "左栏 网盘 → 管理网盘。Emby → 管理服务器\n" +
                "左栏 漫听空间 → 漫画 / 音乐。网页 → 地址栏\n" +
                "抖音源 → 手机版 → 刷视频，右侧点赞、评论、收藏\n" +
                "移动抓底部横条，缩放拖下角。底部唱片控制音乐\n" +
                "片库底部 环境 → 只看风景，轻捏或按 A 恢复面板\n" +
                "虚拟环境 → 环境 → 透视窗 / 重绘窗\n" +
                "环境 → 场景管理 → 刷新导入 / 隐藏 / 恢复 / 删除外部包");

            Column(672, "PICO 头显  ·  播放中打开顶栏",
                "避开按钮按 A 显隐工具栏。眼追看银幕轻捏，双捏暂停或继续\n" +
                "顶栏 → 分段选集 / 弹幕 / 爱心收藏，B站长按爱心三连\n" +
                "B站评论 → 简介 / 推荐 / 写评论，拖标题移动，复位还原\n" +
                "空间格式（2D）→ 投影与视角 → 平面 / VR 180°或360°\n" +
                "投影与视角 → 自动识别 / 屏幕弯曲 / VR 缩放 / 垂直校准\n" +
                "画面分两幅 → 空间格式 → 立体与 3D → 左右或上下 3D\n" +
                "转立体 → 空间格式 → 立体与 3D → 端侧 3D / 电脑实时 3D\n" +
                "立体与 3D → 画面比例、深度预设、高级调校、视差、左右眼\n" +
                "空间格式 → 透视与抠像 → 绿幕、蓝幕、透明通道或 AI 人像\n" +
                "画质与色调 → 播放与增强 → 清晰度 / 倍速 / HDR 直出\n" +
                "播放与增强 → 低清超分（自动 / Anime4K）/ 流畅补帧\n" +
                "画质与色调 → 色彩与锐化 → 预设 / 亮度 / 对比度 / 色温\n" +
                "色彩与锐化 → 色调 / 饱和度 / 锐化 / 恢复默认\n" +
                "顶栏 亮度 → 羽化 / 羽化随3D / 银幕光晕 / 环境染光\n" +
                "顶栏 字幕 → 字幕轨道 → 开关 / 刷新字幕 / 主副轨及偏移\n" +
                "字幕 → 转写与翻译 → 在线转写 / 双语翻译 / 端侧模型管理\n" +
                "字幕 → 样式与位置 → 立体位置 / 字号 / 底衬 / 上下位置\n" +
                "底部 控制 → 防误触锁（长按 B/Y 解锁）、长按倍速、A–B 循环\n" +
                "底部 控制 → 跳过片头片尾 / 时间书签。进度条旁可单条循环\n" +
                "握拳左右拖进度，拉远加速，回起点取消。上下调音量\n" +
                "挥手返回。竖拇指点赞，双指 V 收藏，保持 0.65 秒");

            Column(1284, "Windows 电脑  ·  ABPlayer 桌面端",
                "首次连接 → 同一局域网，数据线接头显，亮屏允许 USB 调试\n" +
                "电脑 头显 → 安装与同步设备 → 选中目标设备\n" +
                "装主程序 → 头显 → 安装头显应用 → 选包安装，选 PICO 包\n" +
                "装第三方源 → 头显 → 装插件包。配置在设置 → 第三方源\n" +
                "共享 → PC 文件夹 → 启动电脑共享服务，保持电脑服务运行\n" +
                "PC 文件夹 → 添加视频文件夹 / 添加图片文件夹\n" +
                "头显 → 同步到头显 → 只勾需要的项目 → 确认后覆盖同步\n" +
                "配对完成可拔线。PICO → PC 文件夹 → 视频查看 / 图片查看\n" +
                "连不上 → 设置 → 同步网卡选与头显同网段的网卡，再同步\n" +
                "电脑代登录 → 头显 → B 站账号 → 扫码登录 → 同步到头显\n" +
                "片匣扫描与刮削 → AVM 片匣 → 打开 AVM 片匣 Web\n" +
                "设置 → 网盘与 Emby → 添加后仅同步网盘或仅同步 Emby\n" +
                "导入环境 → USB 连接 → 头显 → 场景管理 → 导入场景包\n" +
                "电脑转立体 → 先启电脑共享服务 → 3D 转换 → 启动\n" +
                "服务就绪 → 头显 → 补同步 PC 3D → 回头显选电脑实时 3D\n" +
                "3D 转换 → 实时 3D 效果（改档后重启转换服务）\n" +
                "3D 转换 → 视频 3D 模型 / 图片 3D 模型 / AI 字幕模型\n" +
                "B站取流异常 → 3D 转换 → 更新取流组件\n" +
                "离线转片 → 3D 转换 → 完整转换 → 提交视频\n" +
                "缓存管理 → 刷新队列 / 转换速度 / 固定缓存 / 清理未固定\n" +
                "设置 → 下载镜像。重新配对 → 设置 → 首次引导 → 重新运行");

            var note = PanelText(page, "Guide note", "找不到入口时先确认设备、版本、片源、登录和连接状态。看不清就问用户，不索取或复述密码、验证码和令牌。删除或覆盖前先确认。", 20, style.muted, true);
            Box(note.rectTransform, 60, 973, 1800, 48);
        }

        bool browsingLightSavePending;

        void ScheduleBrowsingLightSave()
        {
            if (!Application.isPlaying) return;
            browsingLightSavePending = true;
            CancelInvoke(nameof(FlushBrowsingLightSave));
            Invoke(nameof(FlushBrowsingLightSave), .35f);
        }

        void FlushBrowsingLightSave()
        {
            if (!browsingLightSavePending) return;
            browsingLightSavePending = false;
            Relighted.SetBrowsingEnvironmentLight(Relighted.GetBrowsingEnvironmentLight(), persist: true);
        }

        void BuildBrowsingLightRow(RectTransform page, CatalogAppearance style, float y)
        {
            const int minPct = 20, maxPct = 100, stepPct = 5;
            int CurrentPct() => Mathf.Clamp(Mathf.RoundToInt(Relighted.GetBrowsingEnvironmentLight() * 100f), minPct, maxPct);

            Slider slider = null;
            TMP_Text readout = null;
            Button nativeBtn = null;

            void SyncVisuals()
            {
                int pct = CurrentPct();
                if (slider) slider.SetValueWithoutNotify(pct);
                if (readout) readout.text = pct >= maxPct ? "100% · 原色" : pct + "%";
                if (nativeBtn) SetPillSelected(nativeBtn, pct >= maxPct);
            }

            void ApplyPercent(int pct, bool immediateSave)
            {
                int clamped = Mathf.Clamp(pct, minPct, maxPct);
                Relighted.SetBrowsingEnvironmentLight(clamped * .01f, persist: immediateSave && Application.isPlaying);
                if (!immediateSave) ScheduleBrowsingLightSave();
                else browsingLightSavePending = false;
                SyncVisuals();
            }

            var minus = PillButton(page, "-", () =>
            {
                Haptics.Click();
                ApplyPercent(CurrentPct() - stepPct, immediateSave: true);
            }, style, false, false, 24f);
            minus.name = "BrowsingLight-";
            var minusTxt = minus.GetComponentInChildren<TMP_Text>(true);
            if (minusTxt) minusTxt.fontStyle = FontStyles.Bold;
            Place((RectTransform)minus.transform, -294f, y, 64f, 56f);

            var sliderRoot = Rect(page, "BrowsingLightSlider");
            Place(sliderRoot, -4f, y, 484f, 56f);
            Surface(sliderRoot, Color.clear, true, null);

            var track = Rect(sliderRoot, "Track");
            track.anchorMin = new Vector2(0f, .5f);
            track.anchorMax = new Vector2(1f, .5f);
            track.pivot = new Vector2(.5f, .5f);
            track.offsetMin = new Vector2(10f, -5f);
            track.offsetMax = new Vector2(-10f, 5f);
            RoundedSurface(track, new Color(0f, 0f, 0f, .28f), 5f, false);

            var fillArea = Rect(sliderRoot, "Fill area");
            fillArea.anchorMin = new Vector2(0f, .5f);
            fillArea.anchorMax = new Vector2(1f, .5f);
            fillArea.pivot = new Vector2(.5f, .5f);
            fillArea.offsetMin = new Vector2(10f, -5f);
            fillArea.offsetMax = new Vector2(-10f, 5f);

            var fill = Rect(fillArea, "Fill");
            fill.anchorMin = Vector2.zero;
            fill.anchorMax = new Vector2(1f, 1f);
            fill.offsetMin = fill.offsetMax = Vector2.zero;
            RoundedSurface(fill, new Color(1f, 1f, 1f, .86f), 5f, false);

            var handleArea = Rect(sliderRoot, "Handle slide area");
            handleArea.anchorMin = new Vector2(0f, .5f);
            handleArea.anchorMax = new Vector2(1f, .5f);
            handleArea.pivot = new Vector2(.5f, .5f);
            handleArea.offsetMin = new Vector2(13f, -13f);
            handleArea.offsetMax = new Vector2(-13f, 13f);

            var handle = Rect(handleArea, "Handle");
            handle.sizeDelta = new Vector2(26f, 0f);
            var handleImg = RoundedSurface(handle, Color.white, 13f, true);

            slider = sliderRoot.gameObject.AddComponent<Slider>();
            slider.direction = Slider.Direction.LeftToRight;
            slider.transition = Selectable.Transition.None;
            slider.minValue = minPct;
            slider.maxValue = maxPct;
            slider.wholeNumbers = true;
            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.targetGraphic = handleImg;

            var plus = PillButton(page, "+", () =>
            {
                Haptics.Click();
                ApplyPercent(CurrentPct() + stepPct, immediateSave: true);
            }, style, false, false, 24f);
            plus.name = "BrowsingLight+";
            var plusTxt = plus.GetComponentInChildren<TMP_Text>(true);
            if (plusTxt) plusTxt.fontStyle = FontStyles.Bold;
            Place((RectTransform)plus.transform, 286f, y, 64f, 56f);

            readout = PanelText(page, "BrowsingLightValue", "", 21f, style.ink);
            readout.alignment = TextAlignmentOptions.Midline;
            Place(readout.rectTransform, 414f, y, 164f, 50f);

            nativeBtn = PillButton(page, "原色 100%", () =>
            {
                Haptics.Click();
                ApplyPercent(maxPct, immediateSave: true);
            }, style, true, false, 20f);
            nativeBtn.name = "BrowsingLightNative";
            Place((RectTransform)nativeBtn.transform, 582f, y, 144f, 56f);

            SyncVisuals();
            slider.onValueChanged.AddListener(v => ApplyPercent(Mathf.RoundToInt(v), immediateSave: false));

            System.Action<float> listener = null;
            listener = _ =>
            {
                if (!slider)
                {
                    Relighted.OnBrowsingEnvironmentLightChanged -= listener;
                    return;
                }
                SyncVisuals();
            };
            Relighted.OnBrowsingEnvironmentLightChanged += listener;
        }

#if ABPLAYER_FIELD_DEBUG && UNITY_ANDROID && !UNITY_EDITOR
        void ExportUi() => PicoUiSnapshot.Export();
#endif
    }
}
#endif
