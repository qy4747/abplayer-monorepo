using System;
using System.Linq;
using System.Reflection;
using TMPro;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer.Editor
{
    // Run the real view builders without opening media, requesting permissions or saving settings.
    static class UiCheck
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

        static object Call(Component view, string method, params object[] args) =>
            view.GetType().GetMethod(method, Private).Invoke(view, args);

        static void CheckPage(RectTransform root, string tab, string control)
        {
            var button = root.GetComponentsInChildren<Button>().Single(b => b.name == tab);
            button.onClick.Invoke();
            var visible = root.GetComponentsInChildren<Button>();
            if (!visible.Any(b => b.name == control))
                throw new BuildFailedException($"Quest {tab}: missing {control}");
            var corners = new Vector3[4];
            var boxes = visible.Select(b =>
            {
                ((RectTransform)b.transform).GetWorldCorners(corners);
                Vector3 min = root.InverseTransformPoint(corners[0]), max = root.InverseTransformPoint(corners[2]);
                return (button: b, bounds: Rect.MinMaxRect(min.x, min.y, max.x, max.y));
            }).ToArray();
            foreach (var a in boxes)
            {
                if (a.bounds.width <= 0 || a.bounds.height <= 0 || a.bounds.xMin < root.rect.xMin - .1f ||
                    a.bounds.xMax > root.rect.xMax + .1f || a.bounds.yMax > root.rect.yMax + .1f ||
                    a.bounds.yMin < root.rect.yMin - .1f)
                    throw new BuildFailedException($"Quest {tab}: {a.button.name} outside panel {a.bounds}");
                foreach (var b in boxes)
                    if (a.button != b.button && a.bounds.Overlaps(b.bounds) &&
                        !a.button.transform.IsChildOf(b.button.transform) && !b.button.transform.IsChildOf(a.button.transform))
                        throw new BuildFailedException($"Quest {tab}: {a.button.name} overlaps {b.button.name}");
            }
        }

        static void CheckMusicStageBacking(GameObject owner, RectTransform backing, CatalogAppearance style)
        {
            var home = owner.AddComponent<CatalogHomeView>();
            typeof(CatalogHomeView).GetField("appearance", Private).SetValue(home, style);
            var transition = owner.AddComponent<CatalogPlaybackTransition>();
            typeof(CatalogPlaybackTransition).GetField("home", Private).SetValue(transition, home);
            typeof(CatalogPlaybackTransition).GetField("backing", Private).SetValue(transition, backing);
            typeof(CatalogPlaybackTransition).GetField("backingFace", Private).SetValue(transition, backing);
            var stage = owner.AddComponent<LoungeMusicStage>();
            var instance = typeof(LoungeMusicStage).GetField("instance", BindingFlags.NonPublic | BindingFlags.Static);
            var previous = instance.GetValue(null);
            try
            {
                instance.SetValue(null, stage);
                backing.gameObject.SetActive(false);
                // Track changes resync the hidden library backing while the stage is open.
                foreach (bool onStage in new[] { true, true, false })
                {
                    typeof(LoungeMusicStage).GetField("active", Private).SetValue(stage, onStage);
                    Call(transition, "SyncBackingVisibility");
                    if (backing.gameObject.activeSelf == onStage)
                        throw new BuildFailedException($"Quest library backing visibility during music stage={onStage}");
                }
            }
            finally { instance.SetValue(null, previous); }
        }

        public static void Run()
        {
            CatalogHomeView.CheckHomeGrid();
            Interaction.InputDetector.CheckGlobalHandGestures();
            PlaybackLoadingHud.CheckBadgeDebut();
            var style = Resources.Load<CatalogAppearance>("CatalogAppearance");
            var owner = new GameObject("Quest UI check");
            RectTransform Panel(float width, float height)
            {
                var go = new GameObject("Panel", typeof(RectTransform), typeof(Canvas));
                go.transform.SetParent(owner.transform, false);
                go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                var root = (RectTransform)go.transform;
                root.sizeDelta = new Vector2(width, height);
                return root;
            }
            T Popup<T>(RectTransform root) where T : Component
            {
                var view = owner.AddComponent<T>();
                typeof(T).GetField("front", Private).SetValue(view, root);
                typeof(T).GetField("cachedStyle", Private).SetValue(view, style);
                if (view is PlaybackTonePopup)
                {
                    var source = new PlaybackSourceDescriptor();
                    foreach (var key in new[] { "4k_hdr", "4k", "2k", "1080p60_hdr", "1080p", "720p" })
                        source.Qualities.Add(new PlaybackQualityOption { Key = key });
                    var manager = owner.AddComponent<VideoPlayerManager>();
                    typeof(VideoPlayerManager).GetField("originalDescriptor", Private).SetValue(manager, source);
                    typeof(T).GetField("manager", Private).SetValue(view, manager);
                }
                Call(view, "BuildBody", style);
                return view;
            }
            try
            {
                CheckMusicStageBacking(owner, Panel(style.panel.x, style.panel.y), style);
                var light = Panel(BrightnessController.BrightnessModeTopBarWidth, 90);
                var brightness = light.gameObject.AddComponent<BrightnessController>();
                var slider = new GameObject("Brightness", typeof(RectTransform), typeof(Slider)).GetComponent<RectTransform>();
                slider.SetParent(light, false);
                slider.anchorMin = slider.anchorMax = new Vector2(1, .5f);
                slider.localScale = Vector3.one * .4f;
                brightness.brightnessSlider = slider.GetComponent<Slider>();
                brightness.brightnessMode = true;
                Call(brightness, "EnsureImmersiveRelightToggle");
                float edge = light.rect.xMin + 58;
                var corners = new Vector3[4];
                foreach (string name in new[] { "Brightness", "羽化模式", "羽化联动3D", "银幕光晕", "环境染光" })
                {
                    var control = (RectTransform)light.Find(name);
                    control.GetWorldCorners(corners);
                    if (!control.gameObject.activeSelf || corners[0].x < edge + 7.9f || corners[2].x > light.rect.xMax - 8)
                        throw new BuildFailedException($"Quest brightness layout: {name}");
                    edge = corners[2].x;
                }

                var settings = Panel(1920, 1080);
                var view = owner.AddComponent<SettingsPanelView>();
                var version = new GameObject("appVersion", typeof(RectTransform));
                version.transform.SetParent(settings, false);
                view.versionCode = new GameObject("versionCode", typeof(RectTransform)).AddComponent<TextMeshProUGUI>();
                view.versionCode.transform.SetParent(version.transform, false);
                Call(view, "BuildConnectionForm");
                CheckPage(settings, "播放与画面", "OpenDepthCalibrationDemo");
                CheckPage(settings, "播放与画面", "ToggleBottomProgress");
                var progress = settings.GetComponentsInChildren<Button>().Single(b => b.name == "ToggleBottomProgress");
                var progressLabel = progress.GetComponentInChildren<TMP_Text>();
                string initial = progressLabel.text;
                progress.onClick.Invoke();
                if (progressLabel.text == initial) throw new BuildFailedException("Quest progress switch did not toggle");
                progress.onClick.Invoke();
                if (progressLabel.text != initial) throw new BuildFailedException("Quest progress switch did not reset");
                CheckPage(settings, "声音与环境", "SettingsSpatialEnvironment");
                CheckPage(settings, "声音与环境", "BrowsingLightNative");
                float savedBrowsing = Relighted.GetBrowsingEnvironmentLight();
                float savedPlayback = Relighted.GetExternalIntensity();
                try
                {
                    Relighted.SetBrowsingEnvironmentLight(1f);
                    settings.GetComponentsInChildren<Button>().Single(b => b.name == "BrowsingLight-").onClick.Invoke();
                    if (!Mathf.Approximately(Relighted.GetBrowsingEnvironmentLight(), .95f) ||
                        !Mathf.Approximately(Relighted.GetExternalIntensity(), savedPlayback))
                        throw new BuildFailedException("Quest browsing light did not decouple from playback brightness");
                    settings.GetComponentsInChildren<Button>().Single(b => b.name == "BrowsingLightNative").onClick.Invoke();
                    if (!Mathf.Approximately(Relighted.GetBrowsingEnvironmentLight(), 1f))
                        throw new BuildFailedException("Quest browsing light native reset failed");
                }
                finally { Relighted.SetBrowsingEnvironmentLight(savedBrowsing); }
                CheckPage(settings, "界面与手势", "ManageSidebarButton");
                CheckPage(settings, "连接与账号", "SaveConnections");
                var token = settings.GetComponentsInChildren<TMP_InputField>().Single(f => f.name == "AvmToken");
                token.SetTextWithoutNotify("synthetic-input-sentinel");
                var data = UiSnapshot.Tree(settings, true).ToString();
                if (data.Contains("synthetic-input-sentinel") || !data.Contains("SaveConnections") ||
                    !data.Contains("AudioModeOff") || !data.Contains("xywh"))
                    throw new BuildFailedException("Quest UI export omitted controls or exposed input");
                CheckPage(settings, "手势练习", "重新练习");
                var drawings = settings.GetComponentsInChildren<Graphic>().Where(g => g.name == "Gesture").ToArray();
                if (drawings.Length != 5 || drawings.Any(g => g.raycastTarget) || settings.GetComponentInChildren<TMP_InputField>())
                    throw new BuildFailedException("Quest practice must show five passive drawings");
                var action = typeof(SettingsPanelView).GetMethod("ReportGesture", Private).GetParameters()[0].ParameterType;
                foreach (string step in new[] { "Back", "Seek", "Volume", "Like", "Collect", "Like" })
                    Call(view, "ReportGesture", Enum.Parse(action, step), 1f);
                if (settings.GetComponentsInChildren<TMP_Text>().Count(t => t.text == "识别成功") != 5)
                    throw new BuildFailedException("Quest practice did not mark all five poses");
                settings.GetComponentsInChildren<Button>().Single(b => b.name == "重新练习").onClick.Invoke();
                if (settings.GetComponentsInChildren<TMP_Text>().Any(t => t.text == "识别成功"))
                    throw new BuildFailedException("Quest practice reset left a completed pose");
                settings.GetComponentsInChildren<Button>().Single(b => b.name == "使用帮助").onClick.Invoke();
                var paths = settings.GetComponentsInChildren<TMP_Text>().Where(t => t.name == "Paths").ToArray();
                if (paths.Length != 3 || !paths.Any(t => t.text.Contains("进度条放底部")) ||
                    !paths.Any(t => t.text.Contains("电脑实时 3D")) || !paths.Any(t => t.text.Contains("同步到头显")) ||
                    settings.GetComponentInChildren<TMP_InputField>() || settings.Find("AVM connections/ConnectionStatus").gameObject.activeSelf)
                    throw new BuildFailedException("Quest help missing paths or showing connection controls");
                CheckPage(settings, "播放与画面", "TogglePreferPartSwitch");
                CheckPage(settings, "连接与账号", "ClearToken");
                if (token.text != "synthetic-input-sentinel") throw new BuildFailedException("Quest tab lost edits");

                var tone = Panel(680, 466);
                Popup<PlaybackTonePopup>(tone);
                CheckPage(tone, "播放与增强", "超分_Anime4K");
                CheckPage(tone, "色彩与锐化", "锐化+");

                var subtitle = Panel(660, 556);
                var sub = Popup<PlaybackSubtitlePopup>(subtitle);
                void Layout(Component popup, RectTransform panel, string method, params object[] parameters)
                {
                    Call(popup, method, parameters);
                    panel.sizeDelta = (Vector2)popup.GetType().GetField("currentPanelSize", Private).GetValue(popup);
                }
                foreach (var entry in new[] { ("字幕轨道", "刷新字幕"), ("转写与翻译", "离线模型管理"), ("样式与位置", "字幕下移") })
                {
                    subtitle.GetComponentsInChildren<Button>().Single(b => b.name == entry.Item1).onClick.Invoke();
                    Layout(sub, subtitle, "UpdateDynamicRowLayout", true, true);
                    CheckPage(subtitle, entry.Item1, entry.Item2);
                    if (entry.Item2 == "离线模型管理")
                    {
                        sub.OpenModelSubPage();
                        if (subtitle.GetComponentsInChildren<Button>().Any(b => b.name == entry.Item2))
                            throw new BuildFailedException("Quest subtitle track controls cover model management");
                        sub.CloseModelSubPage();
                        if (!subtitle.GetComponentsInChildren<Button>().Any(b => b.name == entry.Item2))
                            throw new BuildFailedException("Quest subtitle model back lost transcription tab");
                    }
                }
                var format = Panel(680, 980);
                var fmt = Popup<PlaybackFormatPopup>(format);
                foreach (var entry in new[] { ("投影与视角", "重新识别"), ("立体与 3D", "端侧实时 3D"), ("透视与抠像", "RvmMattingToggle") })
                {
                    format.GetComponentsInChildren<Button>().Single(b => b.name == entry.Item1).onClick.Invoke();
                    Layout(fmt, format, "UpdateDynamicLayout", true, true, true, true, true, true, true, true, true);
                    CheckPage(format, entry.Item1, entry.Item2);
                    if (format.GetComponentsInChildren<Button>().Any(b => b.name == "左右眼_RL") != (entry.Item1 == "立体与 3D"))
                        throw new BuildFailedException("Eye order controls must stay on the stereo tab");
                }
                Debug.Log("[ABPlayerQuest] Brightness layout, UI sections, model return, connection draft and snapshot redaction verified");
            }
            finally { UnityEngine.Object.DestroyImmediate(owner); }
        }
    }
}
