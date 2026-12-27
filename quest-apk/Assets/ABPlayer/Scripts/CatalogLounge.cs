using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;
using Provider = ABPlayer.ExternalSourceClient.LoungeProvider;

namespace ABPlayer
{
    /// <summary>
    /// Native main-panel "漫听空间" tab + shared comic reader / CloudDrive comic &amp; music dispatch.
    /// Reuses CatalogHomeView's frosted backdrop, left navigation rail, bottom move/resize bar,
    /// SharedUI compositor layer, search box, and modal popups.
    /// </summary>
    public sealed partial class CatalogHomeView
    {
        public const string LoungeSourceId = "lounge";

        readonly List<ExternalModeInfo> loungeModes = new();
        readonly List<ExternalChannelTab> loungeChannels = new();
        readonly Dictionary<string, string> loungeSelections = new(StringComparer.Ordinal);
        Dictionary<string, LoungeItem> loungeItemMap = new(StringComparer.Ordinal);
        readonly Dictionary<string, IdjPluginAuthProfile> loungePluginAuth = new(StringComparer.Ordinal);
        readonly HashSet<string> loungePluginAuthFetching = new(StringComparer.Ordinal);
        readonly Stack<(string folder, string name)> loungeLocalStack = new();
        List<ExternalFilterGroup> loungeFilters = new();

        bool loungeMusicMode;
        bool loungeLocalMode;
        bool loungeBiliMode;
        bool loungeModesLoaded;
        bool loungeChannelsLoaded;
        bool loungeForceMetadataRefresh;
        bool loungePendingAuthRefresh;
        int loungeEndpointVersion = -1;
        int loungeDetailVersion;
        int loungeDetailRouteIdx;
        int loungeDetailPage;
        int loungeAuthVersion;
        string loungeChannelId = "";
        string loungeLocalFolder = "";
        string loungeLocalName = "";
        bool loungePlaylistActive;
        string loungePlaylistTitle = "";
        LoungeItem loungePlaylistSourceItem;
        List<LoungeItem> loungePlaylistTracks = new();
        List<CatalogMedia> loungePlaylistReturnItems;
        Dictionary<string, LoungeItem> loungePlaylistReturnMap;
        string loungePlaylistReturnNext = "";
        float loungePlaylistReturnOffset;
        LoungeFiles loungeLocalSource;
        LoungeComicReader comicReader;
        Coroutine loungeQrCoroutine;
        LoungeLoginRelay loungeLoginRelay;
        LoungeAudioController loungeBoundAudio;

        public bool InLounge => Source == LoungeSourceId && !InTasks;
        public bool IsLoungeComicGrid => InLounge && !loungeMusicMode && !loungeLocalMode;
        public bool IsLoungeMusicGrid => InLounge && loungeMusicMode && !loungeLocalMode;
        public bool IsComicReaderOpen => comicReader != null && comicReader.IsOpen;
        internal LoungeComicReader ComicReader => comicReader;

        ExternalModeInfo CurrentLoungeMode()
        {
            for (int i = 0; i < loungeModes.Count; i++)
            {
                var m = loungeModes[i];
                if (loungeMusicMode ? ExternalSourceRules.IsMusicMode(m.Group, m.Capabilities)
                                    : ExternalSourceRules.IsComicMode(m.Group, m.Capabilities))
                    return m;
            }
            return null;
        }

        ExternalChannelTab CurrentLoungeChannel()
        {
            for (int i = 0; i < loungeChannels.Count; i++)
                if (loungeChannels[i].Id == loungeChannelId) return loungeChannels[i];
            return loungeChannels.Count > 0 ? loungeChannels[0] : null;
        }

        LoungeComicReader EnsureComicReader()
        {
            if (comicReader) return comicReader;
            comicReader = gameObject.GetComponent<LoungeComicReader>() ?? gameObject.AddComponent<LoungeComicReader>();
            comicReader.Initialize(this, mainCanvas ? mainCanvas.transform : transform);
            comicReader.ToolbarChanged += OnComicReaderToolbarChanged;
            return comicReader;
        }

        void OnComicReaderToolbarChanged()
        {
            if (!visible || !header) return;
            bool reading = IsComicReaderOpen;
            if (reading)
            {
                if (body) body.gameObject.SetActive(false);
                Presentation?.SetComicMode(true);
                UIController.GetInstance()?.SetComicViewing(true, comicReader.ToolbarVisible, comicReader.ReaderScale);
                Clear(header);
                BuildToolbar();
            }
            else
            {
                UIController.GetInstance()?.SetComicViewing(false);
                Presentation?.SetComicMode(false);
                if (body) body.gameObject.SetActive(true);
                Clear(header);
                BuildToolbar();
                DrawGrid(false);
            }
        }

        internal void OpenComicChapter(List<LoungeItem> chapters, LoungeItem chapter, bool resume = true, bool end = false, int explicitStartPage = -1)
        {
            if (chapter == null) return;
            CloseSearchSuggestions();
            ClosePopup();
            Drawer?.Close();
            EnvironmentDockButton.Instance?.ClosePopup();
            LoungeMusicDockButton.Instance?.ClosePopup();
            var reader = EnsureComicReader();
            reader.OpenChapter(chapters, chapter, resume, end, explicitStartPage);
        }

        public void CloseComicReader(bool rebuildUi = true)
        {
            if (!comicReader || !comicReader.IsOpen) return;
            comicReader.Close(notify: rebuildUi);
            if (!rebuildUi)
            {
                Presentation?.SetComicMode(false);
                if (body) body.gameObject.SetActive(true);
            }
        }

        public void OpenLoungeMusic()
        {
            bool switchingKind = !loungeMusicMode || loungeLocalMode;
            loungeMusicMode = true;
            loungeLocalMode = false;
            if (switchingKind) ResetLoungeChannelsAndFilters();
            if (Source != LoungeSourceId || InTasks) Navigate(LoungeSourceId);
            else if (switchingKind || State.Items.Count == 0) Reload();
            else Show();
        }

        public void OpenLoungeComic()
        {
            if (loungeBiliMode && states.TryGetValue(LoungeSourceId + "/" + LoungeSourceId, out var music))
            {
                music.Search = "";
                music.Invalidate();
            }
            loungeBiliMode = false;
            loungeMusicMode = false;
            loungeLocalMode = false;
            ResetLoungeChannelsAndFilters();
            if (Source != LoungeSourceId || InTasks) Navigate(LoungeSourceId);
            else Reload();
        }

        void CleanupLoungePopupState()
        {
            if (loungeQrCoroutine != null)
            {
                StopCoroutine(loungeQrCoroutine);
                loungeQrCoroutine = null;
            }
            loungeLoginRelay?.Dispose();
            loungeLoginRelay = null;
        }

        void EnsureLoungeAudioBound()
        {
            var ctrl = LoungeAudioController.Instance;
            if (ctrl == loungeBoundAudio) return;
            if (loungeBoundAudio) loungeBoundAudio.TrackChanged -= OnLoungeAudioTrackChanged;
            loungeBoundAudio = ctrl;
            if (loungeBoundAudio) loungeBoundAudio.TrackChanged += OnLoungeAudioTrackChanged;
        }

        void OnLoungeAudioTrackChanged()
        {
            if (visible && InLounge && loungeMusicMode && header && !popover)
                RebuildToolbarOrDefer();
        }

        void CleanupLoungeState()
        {
            loungeDetailVersion++;
            loungeAuthVersion++;
            CleanupLoungePopupState();
            if (loungeBoundAudio)
            {
                loungeBoundAudio.TrackChanged -= OnLoungeAudioTrackChanged;
                loungeBoundAudio = null;
            }
            if (comicReader) comicReader.ToolbarChanged -= OnComicReaderToolbarChanged;
        }

        string CurrentLoungePluginId() =>
            !loungeLocalMode && !loungeBiliMode && loungeMusicMode && LoungeRules.TryExtractIdjPluginId(loungeChannelId, out var pid)
                ? pid
                : "";

        void ClearLoungePluginAuthCache()
        {
            CleanupLoungePopupState();
            loungeAuthVersion++;
            loungePluginAuth.Clear();
            loungePluginAuthFetching.Clear();
        }

        void EnsureLoungePluginAuthLoaded(string pluginId, bool forceRefresh = false)
        {
            if (string.IsNullOrEmpty(pluginId) || !loungeMusicMode || loungeLocalMode || !Network.ExternalSources.HasAnyEndpoint)
                return;
            if (!forceRefresh && (loungePluginAuth.ContainsKey(pluginId) || loungePluginAuthFetching.Contains(pluginId)))
                return;
            loungePluginAuthFetching.Add(pluginId);
            StartCoroutine(FetchLoungePluginAuthRoutine(pluginId, forceRefresh, loungeAuthVersion));
        }

        IEnumerator FetchLoungePluginAuthRoutine(string pluginId, bool forceRefresh, int authVer)
        {
            IdjPluginAuthProfile prof = null;
            string err = "";
            yield return Network.LoungeExternalClient.FetchIdjPluginAuth(pluginId, forceRefresh, (p, e) => { prof = p; err = e; });
            loungePluginAuthFetching.Remove(pluginId);
            if (authVer != loungeAuthVersion) yield break;
            loungePluginAuth[pluginId] = prof ?? new IdjPluginAuthProfile { PluginId = pluginId, Supported = false };
            if (visible && InLounge && loungeMusicMode && !loungeLocalMode && header && !popover &&
                CurrentLoungePluginId() == pluginId)
            {
                RebuildToolbarOrDefer();
            }
        }

        void OnLoungeExternalSourcesChanged()
        {
            if (!ready) return;
            var store = Network.ExternalSources;
            if (loungeEndpointVersion != store.StateVersion)
            {
                loungeEndpointVersion = store.StateVersion;
                ResetLoungeBrowseState();
            }
            if (InLounge)
            {
                if (visible) Show();
                else rebuildOnReturn = true;
            }
        }

        void OnLoungeAppResumed()
        {
            if (!loungePendingAuthRefresh && !extPendingAuthRefresh) return;
            loungePendingAuthRefresh = false;
            ResetLoungeBrowseState();
            if (InLounge)
            {
                if (visible) RefreshLounge(forceMetadata: true);
                else rebuildOnReturn = true;
            }
        }

        void ClearLoungePlaylistDrill(bool restoreParent)
        {
            if (!loungePlaylistActive) return;
            loungePlaylistActive = false;
            loungePlaylistTitle = "";
            loungePlaylistSourceItem = null;
            loungePlaylistTracks.Clear();
            if (restoreParent && loungePlaylistReturnItems != null)
            {
                State.Items.Clear();
                State.Items.AddRange(loungePlaylistReturnItems);
                State.Next = loungePlaylistReturnNext ?? "";
                State.Loaded = true;
                State.Offset = loungePlaylistReturnOffset;
                loungeItemMap = loungePlaylistReturnMap;
            }
            loungePlaylistReturnItems = null;
            loungePlaylistReturnMap = null;
            loungePlaylistReturnNext = "";
            loungePlaylistReturnOffset = 0f;
        }

        void ExitLoungePlaylist()
        {
            if (!loungePlaylistActive) return;
            loungeDetailVersion++;
            ClearLoungePlaylistDrill(restoreParent: true);
            if (visible && InLounge && header)
            {
                Clear(header);
                BuildToolbar();
                DrawGrid(restore: true, reuseWindow: true);
            }
        }

        void ResetLoungeChannelsAndFilters()
        {
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeChannels.Clear();
            loungeChannelId = "";
            loungeChannelsLoaded = false;
            loungeFilters.Clear();
            loungeSelections.Clear();
        }

        void ResetLoungeBrowseState()
        {
            loungeDetailVersion++;
            ClearLoungePluginAuthCache();
            loungeModes.Clear();
            loungeModesLoaded = false;
            ResetLoungeChannelsAndFilters();
            Network?.LoungeExternalClient?.ClearCache();
            if (states.TryGetValue(LoungeSourceId + "/" + LoungeSourceId, out var st))
            {
                st.Search = "";
                st.Invalidate();
            }
        }

        void RefreshLounge(bool forceMetadata)
        {
            if (loungePlaylistActive && loungePlaylistSourceItem != null && !forceMetadata)
            {
                OpenLoungePlaylistInline(loungePlaylistSourceItem, isRefresh: true);
                return;
            }
            ClearLoungePlaylistDrill(restoreParent: false);
            if (forceMetadata && !loungeBiliMode)
            {
                ClearLoungePluginAuthCache();
                loungeModesLoaded = false;
                loungeChannelsLoaded = false;
                loungeForceMetadataRefresh = true;
                loungeChannels.Clear();
                loungeFilters.Clear();
                Network?.LoungeExternalClient?.ClearCache();
            }
            Reload();
        }

        void SelectLoungeCategory(bool musicMode)
        {
            if (loungeMusicMode == musicMode && !loungeLocalMode && !loungePlaylistActive) return;
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeMusicMode = musicMode;
            loungeLocalMode = false;
            loungeBiliMode = false;
            ResetLoungeChannelsAndFilters();
            State.Search = "";
            State.Invalidate();
            ConfigureBrowserCells();
            Show();
        }

        void SelectLoungeSource(bool local, bool bili)
        {
            if (loungeLocalMode == local && loungeBiliMode == bili && !loungePlaylistActive) return;
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeLocalMode = local;
            loungeBiliMode = bili;
            loungeLocalStack.Clear();
            loungeLocalFolder = "";
            loungeLocalName = "";
            State.Search = "";
            State.Invalidate();
            ConfigureBrowserCells();
            Show();
        }

        void SelectLoungeChannel(string channelId)
        {
            if (string.IsNullOrEmpty(channelId)) return;
            if (!loungeLocalMode && !loungeBiliMode && !loungePlaylistActive && channelId == loungeChannelId) return;
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeLocalMode = false;
            loungeBiliMode = false;
            loungeChannelId = channelId;
            loungeFilters.Clear();
            loungeSelections.Clear();
            State.Search = "";
            State.Invalidate();
            ConfigureBrowserCells();
            EnsureLoungePluginAuthLoaded(CurrentLoungePluginId());
            Show();
        }

        void SelectLoungeFilter(string key, string value)
        {
            ClosePopup();
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeSelections[key] = value;
            State.Invalidate();
            Show();
        }

        bool DismissLoungeOverlay()
        {
            if (!visible || !InLounge) return false;
            if (loungePlaylistActive)
            {
                ExitLoungePlaylist();
                return true;
            }
            if (!string.IsNullOrEmpty(State.Search))
            {
                State.Search = "";
                Reload();
                return true;
            }
            if (loungeLocalMode && loungeLocalStack.Count > 0)
            {
                var prev = loungeLocalStack.Pop();
                loungeLocalFolder = prev.folder;
                loungeLocalName = prev.name;
                Reload();
                return true;
            }
            return false;
        }

        void BuildComicReaderToolbar(float y, float height, float reserve)
        {
            Presentation.SetHeaderHeight(Style.onlineHeader);
            if (!comicReader || !comicReader.IsOpen) return;
            float left = Style.inset;
            float right = Style.panel.x - Style.inset - reserve;
            float gap = 10f;

            At(header, "← 返回", () => CloseComicReader(true), left, y, 104f, height); left += 104f + gap;
            At(header, "上章", () => comicReader.AdjacentChapter(-1), left, y, 78f, height); left += 78f + gap;
            At(header, "上一页", () => comicReader.TurnPage(-1), left, y, 92f, height); left += 92f + gap;

            // Right-side controls anchored from right edge.
            float r = right;
            At(header, "+", () => comicReader.Zoom(0.12f), r - 52f, y, 52f, height); r -= 52f + 8f;
            At(header, Mathf.RoundToInt(comicReader.ReaderScale * 100f) + "%", () => comicReader.SetScale(1f), r - 82f, y, 82f, height); r -= 82f + 8f;
            At(header, "−", () => comicReader.Zoom(-0.12f), r - 52f, y, 52f, height); r -= 52f + gap;
            At(header, comicReader.CurrentModeText(), () => comicReader.CycleReadingMode(), r - 128f, y, 128f, height, true); r -= 128f + gap;
            if (!comicReader.WebtoonMode)
            {
                if (comicReader.StereoEnabled)
                {
                    At(header, comicReader.StereoSourceLabel, comicReader.ToggleStereoSource, r - 118f, y, 118f, height);
                    r -= 118f + gap;
                }
                At(header, comicReader.StereoLabel, comicReader.ToggleStereo, r - 132f, y, 132f, height, comicReader.StereoEnabled);
                r -= 132f + gap;
            }
            At(header, "下章", () => comicReader.AdjacentChapter(1), r - 82f, y, 82f, height); r -= 82f + gap;
            At(header, "下一页", () => comicReader.TurnPage(1), r - 96f, y, 96f, height); r -= 96f + gap;

            string chapName = comicReader.ActiveChapter?.Label ?? "";
            string titleStr = $"{comicReader.DisplayPage} / {Math.Max(1, comicReader.TotalPages)}" +
                (string.IsNullOrEmpty(chapName) ? "" : "  ·  " + chapName);
            var infoTxt = PanelText(header, "ComicPageInfo", titleStr, Style.labelSize, Style.ink, true);
            infoTxt.textWrappingMode = TextWrappingModes.NoWrap;
            infoTxt.overflowMode = SafeEllipsis(infoTxt.font);
            Box(infoTxt.rectTransform, left, y, Mathf.Max(100f, r - left), height);
        }

        void OpenLoungeSourcePicker()
        {
            var opts = new List<(string id, string label)>();
            if (loungeMusicMode) opts.Add(("__bili__", "B站收藏夹"));
            if (loungeChannels.Count > 0)
            {
                for (int i = 0; i < loungeChannels.Count; i++)
                    opts.Add((loungeChannels[i].Id, loungeChannels[i].DisplayName));
            }
            else if (Network.ExternalSources.HasAnyEndpoint)
            {
                string epName = Network.ExternalSources.ActiveEndpoint?.Name ?? "在线来源";
                opts.Add(("__online__", epName + "（在线）"));
            }
            opts.Add(("__local__", "本机目录"));
            var store = Network.ExternalSources;
            if (store.Endpoints.Count > 1)
                opts.Add(("__endpoint__", "切换插件端点…"));

            string currentId = loungeBiliMode ? "__bili__" : loungeLocalMode ? "__local__" : (loungeChannels.Count > 0 ? loungeChannelId : "__online__");
            Choose(loungeMusicMode ? "选择音乐源" : "选择漫画源", opts.ToArray(), currentId, id =>
            {
                ClosePopup();
                if (id is "__local__" or "__online__" or "__bili__") SelectLoungeSource(id == "__local__", id == "__bili__");
                else if (id == "__endpoint__") OpenExternalEndpointMenu();
                else SelectLoungeChannel(id);
            });
        }

        void BuildLoungeToolbar(float y, float height, float reserve)
        {
            EnsureLoungeAudioBound();
            var store = Network.ExternalSources;
            var ep = store.ActiveEndpoint;
            float left = Style.inset;
            float right = Style.panel.x - Style.inset - reserve;
            float gap = 12f;
            float row2Y = 105f;
            // Always clean 2-row hierarchy (never a 3rd flat pill row eating the grid).
            Presentation.SetHeaderHeight(Style.localHeader);

            // Row 1: [漫画][音乐] + Unified Source Dropdown (music/comic plugins + 本机目录) + Source Account + Search.
            At(header, "漫画", () => SelectLoungeCategory(false), left, y, 96f, height, !loungeMusicMode);
            left += 96f + gap;
            At(header, "音乐", () => SelectLoungeCategory(true), left, y, 96f, height, loungeMusicMode);
            left += 96f + gap;

            string srcLabel = loungeBiliMode ? "B站收藏夹" : loungeLocalMode
                ? "本机目录"
                : (CurrentLoungeChannel()?.DisplayName ?? (ep != null ? ep.Name : "本机目录"));
            float srcW = Mathf.Clamp(srcLabel.Length * Style.labelSize * 0.95f + 56f, 134f, 238f);
            var srcBtn = At(header, srcLabel, OpenLoungeSourcePicker, left, y, srcW, height, true);
            if (Style.dropdownChevron) AddDropdownChevron(srcBtn, srcW);
            left += srcW + gap;

            string activePluginId = CurrentLoungePluginId();
            if (!string.IsNullOrEmpty(activePluginId) &&
                loungePluginAuth.TryGetValue(activePluginId, out var pluginAuth) &&
                pluginAuth != null && pluginAuth.Supported && (pluginAuth.CanQr || pluginAuth.LoggedIn))
            {
                string authCaption = pluginAuth.LoggedIn
                    ? LoungeRules.FormatPluginAccountBadge(pluginAuth.Nickname, pluginAuth.Subtitle)
                    : "跨屏登录";
                float authW = Mathf.Clamp(authCaption.Length * Style.labelSize + 32f, 114f, 198f);
                if (left + authW + 250f <= right)
                {
                    At(header, authCaption, () =>
                    {
                        if (pluginAuth.LoggedIn) OpenLoungePluginAccountPopup(pluginAuth);
                        else OpenLoungePluginQrPopup(pluginAuth.PluginId, pluginAuth.PluginName);
                    }, left, y, authW, height, pluginAuth.LoggedIn);
                    left += authW + gap;
                }
            }

            float searchW = Mathf.Min(420f, Mathf.Max(230f, right - left - 8f));
            float searchX = right - searchW;
            search = Input(header, State.Search,
                loungeBiliMode ? "搜索已选收藏夹中的视频" : loungeMusicMode ? "搜索音乐、歌手或歌单" : "搜索漫画关键词", Style, OnSearchSubmitted);
            Box((RectTransform)search.transform, searchX, Style.toolbarCenterY - Style.searchSize.y * 0.5f, searchW, Style.searchSize.y);
            if (search.targetGraphic) search.targetGraphic.raycastPadding = new Vector4(0f, -6f, 0f, -6f);
            if (!string.IsNullOrEmpty(State.Search))
            {
                var clearBtn = PillButton(search.transform, "×", () => { State.Search = ""; Reload(); }, Style, false, true, 20f);
                clearBtn.name = "清除搜索";
                var cr = (RectTransform)clearBtn.transform;
                cr.anchorMin = cr.anchorMax = cr.pivot = new Vector2(1f, 0.5f);
                cr.anchoredPosition = new Vector2(-72f, 0f);
                cr.sizeDelta = new Vector2(40f, 40f);
                if (search.textViewport) search.textViewport.offsetMax = new Vector2(-118f, search.textViewport.offsetMax.y);
            }
            Presentation.SetCancelPosition((RectTransform)search.transform);

            // Row 2 Right: Context action buttons (刷新 / 插件 / 进入舞台 / 播放全部).
            float r2Right = right;
            At(header, "刷新", () => RefreshLounge(forceMetadata: !loungePlaylistActive), r2Right - 88f, row2Y, 88f, height);
            r2Right -= 100f;

            if (loungeBiliMode && !loungePlaylistActive)
            {
                bool login = Repository.Bilibili.LoggedIn;
                At(header, login ? "管理收藏夹" : "去设置登录", () =>
                {
                    if (login) OpenBiliMusicFolders();
                    else Navigate("settings");
                }, r2Right - 152f, row2Y, 152f, height, true);
                r2Right -= 164f;
            }
            else if (!loungeBiliMode && !loungePlaylistActive && !loungeLocalMode && ep != null && ep.HasAuthUi)
            {
                var activeMode = CurrentLoungeMode();
                At(header, "插件", () =>
                {
                    if (Network.ExternalSources.LaunchLocalAuth(ep, activeMode?.Id ?? ""))
                    {
                        loungePendingAuthRefresh = true;
                        Feedback("正在打开插件管理，返回后将自动刷新源列表…");
                    }
                }, r2Right - 88f, row2Y, 88f, height);
                r2Right -= 100f;
            }

            var audioCtrl = LoungeAudioController.Instance;
            if (loungeMusicMode && audioCtrl != null && audioCtrl.HasSong)
            {
                At(header, "进入舞台", () => LoungeMusicStage.EnterOrRecenter(false), r2Right - 118f, row2Y, 118f, height, true);
                r2Right -= 130f;
            }

            // Row 2 Left: Playlist drill-in header / Search banner / Local breadcrumb / Active source sub-tabs.
            float r2Left = Style.inset;
            if (loungePlaylistActive)
            {
                At(header, "← 返回", ExitLoungePlaylist, r2Left, row2Y, 108f, height);
                r2Left += 120f;
                if (loungePlaylistTracks.Count > 0)
                {
                    At(header, "▶ 播放全部", () =>
                    {
                        LoungeAudioController.Ensure(Network).PlayQueue(loungePlaylistTracks, loungePlaylistTracks[0]);
                        Feedback("开始播放歌单：" + loungePlaylistTitle);
                    }, r2Right - 134f, row2Y, 134f, height, true);
                    r2Right -= 146f;
                }
                string plHeader = $"{loungePlaylistTitle}  ·  共 {loungePlaylistTracks.Count} 首";
                var plTxt = PanelText(header, "LoungePlaylistTitle", plHeader, Style.labelSize, Style.ink);
                plTxt.textWrappingMode = TextWrappingModes.NoWrap;
                plTxt.overflowMode = SafeEllipsis(plTxt.font);
                Box(plTxt.rectTransform, r2Left, row2Y, Mathf.Max(120f, r2Right - r2Left), height);
                return;
            }

            if (!string.IsNullOrEmpty(State.Search))
            {
                At(header, "← 清除搜索", () => { State.Search = ""; Reload(); }, r2Left, row2Y, 146f, height, true);
                r2Left += 160f;
                var qTxt = PanelText(header, "LoungeSearchLabel", $"搜索：{State.Search}", Style.labelSize, Style.ink);
                Box(qTxt.rectTransform, r2Left, row2Y, Mathf.Max(100f, r2Right - r2Left), height);
                return;
            }

            if (loungeLocalMode)
            {
                if (loungeLocalStack.Count > 0)
                {
                    At(header, "← 上一级", () =>
                    {
                        var prev = loungeLocalStack.Pop();
                        loungeLocalFolder = prev.folder;
                        loungeLocalName = prev.name;
                        Reload();
                    }, r2Left, row2Y, 118f, height);
                    r2Left += 130f;
                    At(header, "根目录", () =>
                    {
                        loungeLocalStack.Clear();
                        loungeLocalFolder = "";
                        loungeLocalName = "";
                        Reload();
                    }, r2Left, row2Y, 98f, height);
                    r2Left += 110f;
                }
                if (loungeMusicMode && State.Items.Count > 0)
                {
                    var localTracks = new List<LoungeItem>();
                    foreach (var m in State.Items)
                        if (m != null && loungeItemMap.TryGetValue(m.CanonicalKey, out var li) && li.Kind == LoungeKind.Track)
                            localTracks.Add(li);
                    if (localTracks.Count > 0)
                    {
                        At(header, "▶ 播放全部", () =>
                        {
                            LoungeAudioController.Ensure(Network).PlayQueue(localTracks, localTracks[0]);
                            Feedback($"开始播放本机目录（共 {localTracks.Count} 首）");
                        }, r2Right - 134f, row2Y, 134f, height, true);
                        r2Right -= 146f;
                    }
                }
                string locCaption = string.IsNullOrEmpty(loungeLocalName)
                    ? "Quest/" + LoungeFiles.PublicRelativePath
                    : LoungeFiles.PublicRelativePath + " / " + loungeLocalName;
                var pathTxt = PanelText(header, "LoungeLocalPath", locCaption, Style.labelSize, Style.muted);
                pathTxt.textWrappingMode = TextWrappingModes.NoWrap;
                pathTxt.overflowMode = SafeEllipsis(pathTxt.font);
                Box(pathTxt.rectTransform, r2Left, row2Y, Mathf.Max(120f, r2Right - r2Left), height);
                return;
            }

            if (loungeBiliMode)
            {
                var caption = PanelText(header, "BiliMusicFolders", "我的歌单  ·  仅显示已选的 B站收藏夹", Style.labelSize, Style.muted);
                Box(caption.rectTransform, r2Left, row2Y, r2Right - r2Left, height);
                return;
            }
            if (loungeFilters.Count > 0)
            {
                BuildLoungeFilters(row2Y, height, r2Right);
                return;
            }

            if (State.Loading)
            {
                var ltxt = PanelText(header, "LoungeLoading", "正在读取目录…", Style.labelSize, Style.muted);
                Box(ltxt.rectTransform, r2Left, row2Y, Mathf.Max(140f, r2Right - r2Left), height);
            }
            else if (loungeChannels.Count > 0)
            {
                string chName = CurrentLoungeChannel()?.DisplayName ?? "";
                var ctxt = PanelText(header, "LoungeSourceCaption", $"{chName}  ·  全部推荐", Style.labelSize, Style.muted);
                Box(ctxt.rectTransform, r2Left, row2Y, Mathf.Max(140f, r2Right - r2Left), height);
            }
            else
            {
                string hint = ep == null
                    ? "未检测到外部插件，可点击上方切换「本机目录」"
                    : (loungeMusicMode ? "当前插件暂无音乐源，请点右侧「插件」导入或启用" : "当前插件暂无漫画源，请点右侧「插件」导入或启用");
                var htxt = PanelText(header, "LoungeHint", hint, Style.smallSize, Style.muted);
                Box(htxt.rectTransform, r2Left, row2Y, Mathf.Max(140f, r2Right - r2Left), height);
            }
        }

        void BuildLoungeFilters(float y, float height, float right)
        {
            float x = Style.inset;
            foreach (var group in loungeFilters)
            {
                if (group.Options == null || group.Options.Count == 0) continue;
                string selected = loungeSelections.TryGetValue(group.Key, out string value) ? value : group.Options[0].id;
                bool selectedVisible = false;
                if (loungeFilters.Count == 1)
                {
                    int shown = 0;
                    foreach (var option in group.Options)
                    {
                        float width = Mathf.Clamp(option.label.Length * Style.labelSize + 36f, 90f, 208f);
                        if (x + width + (shown + 1 < group.Options.Count ? 180f : 0f) > right) break;
                        string optId = option.id;
                        At(header, option.label, () => SelectLoungeFilter(group.Key, optId),
                            x, y, width, height, selected == optId);
                        selectedVisible |= selected == optId;
                        x += width + 12f;
                        shown++;
                    }
                    if (shown == group.Options.Count) return;
                }
                string label = selectedVisible ? "更多" : group.Options.Find(o => o.id == selected).label ?? group.Label ?? group.Key;
                float w = Mathf.Min(168f, right - x);
                if (w < 64f) break;
                var filterBtn = At(header, label, () => Choose(group.Label ?? group.Key, group.Options.ToArray(), selected,
                    id => SelectLoungeFilter(group.Key, id)), x, y, w, height, loungeFilters.Count == 1 && !selectedVisible);
                if (Style.dropdownChevron) AddDropdownChevron(filterBtn, w);
                x += w + 12f;
            }
        }

        string LoungeEmptyMessage()
        {
            if (loungeBiliMode)
                return !Repository.Bilibili.LoggedIn ? "请先在设置里登录 B站" :
                    string.IsNullOrEmpty(State.Search) ? "点「管理收藏夹」，选择要当作歌单的 B站收藏夹" : "已选收藏夹里没有匹配的视频";
            if (loungeLocalMode) return LoungeFiles.LocalGuideText;
            if (!Network.ExternalSources.HasAnyEndpoint) return "尚未安装外部插件（可点上方「本机目录」或前往「网盘」浏览本地漫画/音乐）";
            return loungeMusicMode
                ? "当前音乐源暂无内容，可切换其他音乐源或点「订阅 / 插件」检查源状态"
                : "当前漫画源暂无内容，可切换其他漫画源或点「订阅 / 插件」检查源状态";
        }

        IEnumerator BrowseLounge(CatalogBrowseState state, string cursor, Action<CatalogPage> done)
        {
            int version = state.Version;
            bool appending = !string.IsNullOrEmpty(cursor);
            if (!appending)
            {
                loungeDetailVersion++;
                ClearLoungePlaylistDrill(restoreParent: false);
                loungeItemMap.Clear();
            }

            if (loungeBiliMode)
            {
                yield return BrowseBiliMusic(state, version, done);
                yield break;
            }

            // Local device storage mode (Quest/Download/ABPlayer/Lounge).
            if (loungeLocalMode)
            {
                loungeLocalSource ??= new LoungeFiles(Network);
                LoungeListing localList = null;
                string localErr = "";
                yield return loungeLocalSource.Browse(new LoungeQuery
                {
                    Music = loungeMusicMode,
                    Folder = loungeLocalFolder,
                    Name = loungeLocalName,
                    Search = (state.Search ?? "").Trim()
                }, (l, e) => { localList = l; localErr = e; });
                if (state.Version != version) yield break;
                if (localList == null)
                {
                    done?.Invoke(new CatalogPage { Message = string.IsNullOrEmpty(localErr) ? "读取本机目录失败" : localErr });
                    yield break;
                }
                var localPage = new CatalogPage();
                foreach (var item in localList.Items)
                    localPage.Items.Add(WrapLoungeItem(loungeItemMap, item));
                done?.Invoke(localPage);
                yield break;
            }

            if (!Network.ExternalSources.HasAnyEndpoint)
            {
                done?.Invoke(new CatalogPage());
                yield break;
            }

            var client = Network.LoungeExternalClient;
            bool needToolbarRebuild = false;

            bool forceMeta = loungeForceMetadataRefresh;
            loungeForceMetadataRefresh = false;

            if (!loungeModesLoaded)
            {
                List<ExternalModeInfo> modes = null;
                string mErr = "";
                yield return client.FetchModes(forceRefresh: forceMeta, (list, e) => { modes = list; mErr = e; });
                if (state.Version != version) yield break;
                if (!string.IsNullOrEmpty(mErr))
                {
                    done?.Invoke(new CatalogPage { Message = mErr });
                    yield break;
                }
                loungeModes.Clear();
                if (modes != null) loungeModes.AddRange(modes);
                loungeModesLoaded = true;
                needToolbarRebuild = true;
            }

            var activeMode = CurrentLoungeMode();
            if (activeMode == null)
            {
                if (needToolbarRebuild && visible && InLounge && header) RebuildToolbarOrDefer();
                done?.Invoke(new CatalogPage { Message = loungeMusicMode ? "当前插件未提供音乐模式，请点「订阅 / 插件」导入音乐源" : "当前插件未提供漫画模式，请点「订阅 / 插件」导入漫画源" });
                yield break;
            }
            if (!activeMode.Ready)
            {
                if (needToolbarRebuild && visible && InLounge && header) RebuildToolbarOrDefer();
                done?.Invoke(new CatalogPage { Message = activeMode.NeedsLogin ? "请点击「订阅 / 插件」导入或启用源后刷新" : "来源尚未就绪，请点刷新重试" });
                yield break;
            }

            var provider = new Provider(client, activeMode);
            string queryText = (state.Search ?? "").Trim();

            if (!loungeChannelsLoaded && !appending)
            {
                List<ExternalChannelTab> chs = null;
                string cErr = "";
                yield return client.FetchChannels(activeMode.Id, forceRefresh: forceMeta, (list, e) => { chs = list; cErr = e; });
                if (state.Version != version) yield break;
                if (!string.IsNullOrEmpty(cErr))
                {
                    done?.Invoke(new CatalogPage { Message = cErr });
                    yield break;
                }
                loungeChannels.Clear();
                if (chs != null) loungeChannels.AddRange(chs);
                if (loungeChannels.Count > 0 && !loungeChannels.Any(c => c.Id == loungeChannelId))
                {
                    loungeChannelId = loungeChannels[0].Id;
                    loungeFilters.Clear();
                    loungeSelections.Clear();
                }
                loungeChannelsLoaded = true;
                needToolbarRebuild = true;
                EnsureLoungePluginAuthLoaded(CurrentLoungePluginId());
            }
            else if (!appending)
            {
                EnsureLoungePluginAuthLoaded(CurrentLoungePluginId());
            }

            CatalogPage rawPage = null;
            List<ExternalFilterGroup> filters = null;
            if (!string.IsNullOrEmpty(queryText))
            {
                yield return client.Search(activeMode.Id, queryText, cursor, p => rawPage = p);
            }
            else
            {
                if (loungeChannels.Count == 0)
                {
                    if (needToolbarRebuild && visible && InLounge && header) RebuildToolbarOrDefer();
                    done?.Invoke(new CatalogPage());
                    yield break;
                }
                yield return client.FetchFeed(activeMode.Id, loungeChannelId, cursor, loungeSelections,
                    (p, groups) => { rawPage = p; filters = groups; });
            }
            if (state.Version != version) yield break;
            if (rawPage == null)
            {
                done?.Invoke(new CatalogPage { Message = "加载失败，请重试" });
                yield break;
            }
            if (!appending && string.IsNullOrEmpty(queryText) && filters != null)
            {
                needToolbarRebuild |= filters.Count > 0 || loungeFilters.Count > 0;
                loungeFilters = filters;
                foreach (string key in loungeSelections.Keys.ToArray())
                    if (!filters.Exists(g => g.Key == key && g.Options.Exists(o => o.id == loungeSelections[key])))
                        loungeSelections.Remove(key);
            }

            var outPage = new CatalogPage { Message = rawPage.Message, Next = rawPage.Next };
            foreach (var card in rawPage.Items)
            {
                var meta = client.GetMeta(card);
                if (meta == null || meta.ModeId != activeMode.Id) continue;
                var item = new LoungeItem
                {
                    Source = provider,
                    Id = meta.ItemId,
                    Title = card.Title,
                    Artist = meta.Artist,
                    Album = meta.Album,
                    Kind = !loungeMusicMode ? LoungeKind.Comic :
                        LoungeRules.IsTrack(meta.MediaKind, meta.TotalEpisodes) ? LoungeKind.Track : LoungeKind.Album,
                    Entitlement = meta.Entitlement,
                    Cover = provider.Media(card.Cover),
                    Seconds = (int)card.Duration,
                    Extra = meta.ExtraJson
                };
                outPage.Items.Add(WrapLoungeItem(loungeItemMap, item, card.Cover));
            }

            if (visible && InLounge && !appending && header && !popover && (needToolbarRebuild || loungeChannels.Count == 0))
            {
                RebuildToolbarOrDefer();
            }
            done?.Invoke(outPage);
        }

        static CatalogMedia WrapLoungeItem(Dictionary<string, LoungeItem> map, LoungeItem item, string rawCoverUrl = null)
        {
            string itemKey = !string.IsNullOrEmpty(item.Episode)
                ? $"{item.Id}:{item.Episode}:{item.Index}"
                : (item.Id ?? item.Title ?? Guid.NewGuid().ToString("N"));
            string uri = "lounge:" + item.Kind + ":" + (item.Source?.Key ?? "local") + ":" + itemKey;
            string subtitle = item.Entitlement == "preview" ? "试听" : item.Kind switch
            {
                LoungeKind.Folder => item.Artist ?? "文件夹",
                LoungeKind.Comic when item.Children != null => $"合订本 · {item.Children.Count} 章",
                LoungeKind.Album => string.IsNullOrEmpty(item.Artist) ? "歌单 / 专辑" : item.Artist + " · 歌单",
                _ => string.IsNullOrEmpty(item.Artist) ? (item.Album ?? "") : item.Artist
            };
            var media = new CatalogMedia
            {
                Source = LoungeSourceId,
                Uri = uri,
                Title = item.Label,
                Author = subtitle,
                Cover = rawCoverUrl ?? item.Cover?.Url ?? "",
                Duration = item.Seconds,
                Group = item.Kind == LoungeKind.Folder ? "lounge_folder" : null,
                Layout = "mono",
                Projection = "flat"
            };
            map[media.CanonicalKey] = item;
            return media;
        }

        void OpenLoungeMedia(CatalogMedia media)
        {
            if (media == null || !loungeItemMap.TryGetValue(media.CanonicalKey, out var item)) return;

            if (item.Kind == LoungeKind.Folder)
            {
                loungeLocalStack.Push((loungeLocalFolder, loungeLocalName));
                loungeLocalFolder = item.Id ?? "";
                loungeLocalName = item.Title ?? "";
                Reload();
                return;
            }
            if (item.Kind == LoungeKind.Track)
            {
                List<LoungeItem> tracks;
                if (loungePlaylistActive && loungePlaylistTracks.Count > 0)
                {
                    tracks = new List<LoungeItem>(loungePlaylistTracks);
                }
                else
                {
                    tracks = new List<LoungeItem>();
                    foreach (var m in State.Items)
                        if (m != null && loungeItemMap.TryGetValue(m.CanonicalKey, out var li) && li.Kind == LoungeKind.Track)
                            tracks.Add(li);
                    if (tracks.Count == 0) tracks.Add(item);
                }
                LoungeAudioController.Ensure(Network).PlayQueue(tracks, item);
                EnsureLoungeAudioBound();
                Feedback("正在播放：" + item.Label);
                return;
            }
            if (item.Kind == LoungeKind.Chapter)
            {
                OpenComicChapter(new List<LoungeItem> { item }, item);
                return;
            }
            if (item.Kind == LoungeKind.Album)
            {
                OpenLoungePlaylistInline(item, isRefresh: false);
                return;
            }

            // Comic detail -> chapter selector Popup.
            var panel = Popup(item.Label, 140f);
            int ver = ++loungeDetailVersion;
            var loading = PanelText(panel, "Loading",
                $"正在读取「{item.Label}」章节目录…",
                Style.labelSize, Style.muted);
            Box(loading.rectTransform, 24f, 20f, panel.rect.width - 180f, 50f);
            StartCoroutine(LoadLoungeDetailRoutine(item, ver));
        }

        void OpenLoungePlaylistInline(LoungeItem item, bool isRefresh)
        {
            if (item == null || item.Source == null) return;
            ClosePopup();
            int ver = ++loungeDetailVersion;
            Feedback($"正在读取「{item.Label}」曲目列表…");
            StartCoroutine(LoadLoungePlaylistInlineRoutine(item, ver, isRefresh));
        }

        IEnumerator LoadLoungePlaylistInlineRoutine(LoungeItem item, int ver, bool isRefresh)
        {
            var state = State;
            int generation = state.Generation;
            bool Stale() => ver != loungeDetailVersion || !InLounge || State != state || state.Generation != generation;
            LoungeDetail detail = null;
            string err = "";
            yield return item.Source.Detail(item, (d, e) => { detail = d; err = e; });
            if (Stale()) yield break;
            if (detail == null || detail.Routes.Count == 0 || detail.Routes[0].items.Count == 0)
            {
                Feedback(string.IsNullOrEmpty(err) ? "歌单为空或加载失败" : err);
                yield break;
            }

            var tracks = detail.Routes[0].items;
            // Keep the visible page and its click targets together until all tracks are ready.
            var rows = new List<CatalogMedia>(tracks.Count);
            var map = new Dictionary<string, LoungeItem>(tracks.Count, StringComparer.Ordinal);
            for (int i = 0; i < tracks.Count; i++)
            {
                var tr = tracks[i];
                var media = WrapLoungeItem(map, tr, tr.Cover?.Url ?? item.Cover?.Url ?? "");
                media.Title = $"{i + 1:00}  {tr.Label}";
                rows.Add(media);
                if ((i + 1) % 64 == 0 && i + 1 < tracks.Count)
                {
                    yield return null;
                    if (Stale()) yield break;
                }
            }
            if (!loungePlaylistActive && !isRefresh)
            {
                loungePlaylistReturnItems = new List<CatalogMedia>(state.Items);
                loungePlaylistReturnMap = loungeItemMap;
                loungePlaylistReturnNext = state.Next;
                loungePlaylistReturnOffset = Offset;
            }

            // Invalidate any pending parent-page append before it can mix into this playlist.
            state.Invalidate();
            state.Items.AddRange(rows);
            state.Loaded = true;
            loungeItemMap = map;
            loungePlaylistActive = true;
            loungePlaylistSourceItem = item;
            loungePlaylistTitle = !string.IsNullOrEmpty(detail.Title) ? detail.Title : item.Label;
            loungePlaylistTracks = new List<LoungeItem>(tracks);

            if (visible && InLounge && header)
            {
                Clear(header);
                BuildToolbar();
                DrawGrid(restore: true, reuseWindow: true);
            }
        }

        IEnumerator LoadLoungeDetailRoutine(LoungeItem item, int ver)
        {
            LoungeDetail detail = null;
            string err = "";
            yield return item.Source.Detail(item, (d, e) => { detail = d; err = e; });
            if (ver != loungeDetailVersion) yield break;
            if (detail == null || detail.Routes.Count == 0)
            {
                ClosePopup();
                Feedback(string.IsNullOrEmpty(err) ? "目录加载失败" : err);
                yield break;
            }
            loungeDetailRouteIdx = 0;
            var firstItem = detail.Routes[0].items.Count > 0 ? detail.Routes[0].items[0] : null;
            var saved = item.Kind == LoungeKind.Comic ? EnsureComicReader().ReadBookmark(firstItem) : null;
            string targetRoute = saved?.route ?? detail.ResumeRoute;
            if (!string.IsNullOrEmpty(targetRoute))
            {
                int ri = detail.Routes.FindIndex(r => r.id == targetRoute);
                if (ri >= 0) loungeDetailRouteIdx = ri;
            }
            int resumeIdx = ResolveComicResumeIndex(detail, loungeDetailRouteIdx, saved);
            loungeDetailPage = Mathf.Max(0, resumeIdx / 32);
            RenderLoungeComicDetailPopup(detail, item.Label, saved);
        }

        static int ResolveComicResumeIndex(LoungeDetail detail, int routeIndex, (string route, string episode, int page, float ratio)? saved)
        {
            var items = detail.Routes[routeIndex].items;
            if (items.Count == 0) return 0;
            if (saved.HasValue)
            {
                int idx = items.FindIndex(i => i.Route == saved.Value.route && i.Episode == saved.Value.episode);
                if (idx >= 0) return idx;
            }
            int serverIdx = items.FindIndex(i => i.Index == detail.ResumeChapter);
            return serverIdx >= 0 ? serverIdx : 0;
        }

        void RenderLoungeComicDetailPopup(LoungeDetail detail, string fallbackTitle, (string route, string episode, int page, float ratio)? saved)
        {
            const int perPage = 32;
            const int cols = 8;
            loungeDetailRouteIdx = Mathf.Clamp(loungeDetailRouteIdx, 0, Math.Max(0, detail.Routes.Count - 1));
            var route = detail.Routes[loungeDetailRouteIdx];
            var items = route.items;
            int total = items.Count;
            int totalPages = Math.Max(1, Mathf.CeilToInt(total / (float)perPage));
            loungeDetailPage = Mathf.Clamp(loungeDetailPage, 0, totalPages - 1);
            int start = loungeDetailPage * perPage;
            int count = Mathf.Min(perPage, total - start);
            int rows = Mathf.Max(1, Mathf.CeilToInt(count / (float)cols));

            bool hasRoutes = detail.Routes.Count > 1;
            bool hasDesc = !string.IsNullOrEmpty(detail.Description);
            float y = 78f;
            float descH = hasDesc ? 58f : 0f;
            float routeH = hasRoutes ? 54f : 0f;
            float gridH = rows * 56f;
            float footH = 68f;
            float totalH = y + descH + routeH + gridH + footH + 16f;

            string heading = !string.IsNullOrEmpty(detail.Title) ? detail.Title : fallbackTitle;
            var panel = Popup(heading, totalH);
            float innerW = panel.rect.width - 48f;
            var titleTxt = PanelText(panel, "Title", $"{heading}   ·   共 {total} 章", Style.headingSize, Style.ink);
            titleTxt.font = Style.cardTemplate.Title.font;
            Box(titleTxt.rectTransform, 24f, 12f, innerW - 140f, 52f);

            if (hasDesc)
            {
                var d = PanelText(panel, "Desc", detail.Description, Style.smallSize, Style.muted);
                d.textWrappingMode = TextWrappingModes.Normal;
                Box(d.rectTransform, 24f, y, innerW, descH - 6f);
                y += descH;
            }
            if (hasRoutes)
            {
                float rx = 24f;
                for (int r = 0; r < detail.Routes.Count; r++)
                {
                    int idx = r;
                    string rName = detail.Routes[r].title;
                    float rw = Mathf.Clamp(rName.Length * Style.smallSize + 28f, 84f, 180f);
                    if (rx + rw > panel.rect.width - 24f) break;
                    At(panel, rName, () => { loungeDetailRouteIdx = idx; loungeDetailPage = 0; RenderLoungeComicDetailPopup(detail, fallbackTitle, saved); }, rx, y, rw, 42f, r == loungeDetailRouteIdx);
                    rx += rw + 10f;
                }
                y += routeH;
            }

            int resumeIdx = ResolveComicResumeIndex(detail, loungeDetailRouteIdx, saved);
            float cellPitch = innerW / cols;
            float cellW = cellPitch - 12f;
            for (int i = 0; i < count; i++)
            {
                int chIdx = start + i;
                var ch = items[chIdx];
                string lbl = ch.Label;
                if (lbl.Length > 10) lbl = lbl.Substring(0, 10);
                At(panel, lbl, () => OpenComicChapter(items, ch),
                    24f + (i % cols) * cellPitch, y + (i / cols) * 56f, cellW, 44f, chIdx == resumeIdx);
            }

            float footY = totalH - 66f;
            string resumeLbl = resumeIdx > 0 ? $"继续阅读 · {items[resumeIdx].Label}" : "开始阅读";
            if (resumeLbl.Length > 18) resumeLbl = resumeLbl.Substring(0, 18);
            At(panel, resumeLbl, () => OpenComicChapter(items, items[resumeIdx]), 24f, footY, 240f, 48f, true);
            if (totalPages > 1)
            {
                if (loungeDetailPage > 0)
                    At(panel, "上一批", () => { loungeDetailPage--; RenderLoungeComicDetailPopup(detail, fallbackTitle, saved); }, panel.rect.width - 372f, footY, 112f, 48f);
                var pg = PanelText(panel, "ChPage", $"{start + 1}-{start + count} / {total}", Style.smallSize, Style.muted, true);
                Box(pg.rectTransform, panel.rect.width - 256f, footY, 116f, 48f);
                if (loungeDetailPage + 1 < totalPages)
                    At(panel, "下一批", () => { loungeDetailPage++; RenderLoungeComicDetailPopup(detail, fallbackTitle, saved); }, panel.rect.width - 136f, footY, 112f, 48f);
            }
        }

        void OpenLoungePluginAccountPopup(IdjPluginAuthProfile auth)
        {
            if (auth == null || string.IsNullOrEmpty(auth.PluginId)) return;
            string title = string.IsNullOrEmpty(auth.PluginName) ? "音乐插件" : auth.PluginName;
            var panel = Popup($"{title} · 账号管理", 220f);
            float innerW = panel.rect.width - 48f;
            string nick = string.IsNullOrEmpty(auth.Nickname) ? "已登录用户" : auth.Nickname;
            string statusLine = string.IsNullOrEmpty(auth.Subtitle) ? $"当前账号：{nick}" : $"当前账号：{nick}  ·  {auth.Subtitle}";
            var info = PanelText(panel, "AccountInfo", statusLine, Style.headingSize, Style.ink);
            Box(info.rectTransform, 24f, 18f, innerW - 140f, 48f);

            var tip = PanelText(panel, "AccountTip", "登录状态由当前音乐插件管理。可用歌单和音质取决于账号权益。", Style.smallSize, Style.muted);
            tip.textWrappingMode = TextWrappingModes.Normal;
            Box(tip.rectTransform, 24f, 70f, innerW, 48f);

            float bx = 24f;
            float by = 136f;
            At(panel, "刷新账号状态", () =>
            {
                ClosePopup();
                Feedback($"正在刷新 {title} 账号状态…");
                EnsureLoungePluginAuthLoaded(auth.PluginId, forceRefresh: true);
            }, bx, by, 170f, 48f);
            bx += 184f;

            if (auth.CanQr)
            {
                At(panel, "跨屏切换账号", () => OpenLoungePluginQrPopup(auth.PluginId, title), bx, by, 170f, 48f, true);
                bx += 184f;
            }

            At(panel, "退出登录", () =>
            {
                ClosePopup();
                StartCoroutine(LogoutLoungePluginRoutine(auth.PluginId, title));
            }, bx, by, 140f, 48f);
        }

        void OpenLoungePluginQrPopup(string pluginId, string pluginName)
        {
            if (string.IsNullOrEmpty(pluginId)) return;
            string title = string.IsNullOrEmpty(pluginName) ? "音乐插件" : pluginName;
            var panel = Popup($"{title} · 跨屏登录", 396f);
            float w = panel.rect.width - 64f;
            var heading = PanelText(panel, "Title", "在同一 Wi-Fi 下，用电脑浏览器打开下方地址", Style.headingSize, Style.ink);
            Box(heading.rectTransform, 32f, 18f, w - 116f, 54f);
            var code = PanelText(panel, "Pairing", "正在获取登录信息…", 36f, Style.ink);
            code.enableAutoSizing = true;
            code.fontSizeMin = 22f;
            code.fontSizeMax = 36f;
            Box(code.rectTransform, 32f, 84f, w, 76f);
            var statusTxt = PanelText(panel, "Status", "", Style.labelSize, Style.ink);
            statusTxt.textWrappingMode = TextWrappingModes.Normal;
            Box(statusTxt.rectTransform, 32f, 162f, w, 76f);
            var tip = PanelText(panel, "Privacy", "仅限可信的家庭网络。临时网页通过 HTTP 显示一次二维码，关闭窗口即停止配对。", Style.smallSize, Style.muted);
            tip.textWrappingMode = TextWrappingModes.Normal;
            Box(tip.rectTransform, 32f, 242f, w, 52f);
            At(panel, "重新配对", () => OpenLoungePluginQrPopup(pluginId, title), 32f, 318f, 164f, 52f, true);
            CleanupLoungePopupState();
            loungeQrCoroutine = StartCoroutine(LoungePluginQrLoginRoutine(pluginId, title, code, statusTxt));
        }

        static IPAddress HeadsetWifi()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var network = new AndroidJavaClass("java.net.NetworkInterface");
                using var wifi = network.CallStatic<AndroidJavaObject>("getByName", "wlan0");
                using var addresses = wifi?.Call<AndroidJavaObject>("getInetAddresses");
                while (addresses != null && addresses.Call<bool>("hasMoreElements"))
                {
                    using var entry = addresses.Call<AndroidJavaObject>("nextElement");
                    if (IPAddress.TryParse(entry.Call<string>("getHostAddress"), out var ip)
                        && LoungeLoginRelay.PrivateV4(ip)) return ip;
                }
            }
            catch (AndroidJavaException) { }
            return null;
#else
            return IPAddress.Loopback;
#endif
        }

        IEnumerator LoungePluginQrLoginRoutine(string pluginId, string title, TMP_Text code, TMP_Text statusTxt)
        {
            var bind = HeadsetWifi();
            if (bind == null)
            {
                code.text = "未找到可配对的 Wi-Fi 地址";
                statusTxt.text = "请连接家庭 Wi-Fi 后重新配对。";
                yield break;
            }
            IdjPluginQrStart started = null;
            yield return Network.LoungeExternalClient.StartIdjPluginQrLogin(pluginId, r => started = r);
            if (!code || !statusTxt) yield break;
            code.text = "";
            if (started == null || !started.Ok)
            {
                statusTxt.text = $"获取二维码失败：{started?.Error ?? "未知错误"}";
                yield break;
            }
            Texture2D qr = null;
            try
            {
                qr = BilibiliLoginCode.Render(started.QrUrl);
                if (qr) loungeLoginRelay = new LoungeLoginRelay(bind, qr.EncodeToPNG(), started.ExpiresInSec);
            }
            catch (Exception) { /* Never log provider URLs or pairing secrets. */ }
            finally { if (qr) Destroy(qr); }
            var relay = loungeLoginRelay;
            if (relay == null)
            {
                statusTxt.text = "无法开启配对，请检查 Wi-Fi 或重新配对。";
                yield break;
            }
            float deadline = Time.realtimeSinceStartup + started.ExpiresInSec;
            float expires = Mathf.Min(deadline, Time.realtimeSinceStartup + 180);
            code.text = $"{relay.Address}     配对码  {relay.Pin}";
            while (!relay.Delivered && !relay.Closed && code && statusTxt && Time.realtimeSinceStartup < expires)
            {
                statusTxt.text = $"输入六位配对码，再用手机 {title} App 扫电脑上的二维码。   {Mathf.CeilToInt(expires - Time.realtimeSinceStartup)} 秒";
                yield return new WaitForSecondsRealtime(.5f);
            }
            relay.Dispose();
            if (!code || !statusTxt) yield break;
            code.text = "";
            if (!relay.Delivered)
            {
                statusTxt.text = "配对已关闭，请重新配对。";
                yield break;
            }
            statusTxt.text = $"请用 {title} App 扫电脑上的二维码并确认登录。";
            while (Time.realtimeSinceStartup < deadline && statusTxt)
            {
                yield return new WaitForSecondsRealtime(started.PollIntervalSec);
                if (!statusTxt) yield break;
                IdjPluginQrPoll polled = null;
                yield return Network.LoungeExternalClient.PollIdjPluginQrLogin(pluginId, started.SessionId, r => polled = r);
                if (!statusTxt) yield break;
                if (polled == null || !polled.Ok) continue;

                if (polled.Status == "scanned")
                {
                    statusTxt.text = string.IsNullOrEmpty(polled.Message) ? "已扫码，请在手机端确认登录…" : polled.Message;
                }
                else if (polled.Status == "confirmed")
                {
                    if (polled.Profile != null)
                        loungePluginAuth[pluginId] = polled.Profile;
                    else
                        loungePluginAuth.Remove(pluginId);

                    string acct = string.IsNullOrEmpty(polled.Account) ? "已登录" : polled.Account;
                    string sub = string.IsNullOrEmpty(polled.Subtitle) ? "" : $"（{polled.Subtitle}）";
                    loungeQrCoroutine = null;
                    ClosePopup();
                    Feedback($"已登录 {title}：{acct}{sub}");
                    Network?.LoungeExternalClient?.ClearCache();
                    State.Invalidate();
                    if (visible && InLounge && header) { Clear(header); BuildToolbar(); }
                    if (polled.Profile == null) EnsureLoungePluginAuthLoaded(pluginId, forceRefresh: true);
                    Reload();
                    yield break;
                }
                else if (polled.Status == "expired")
                {
                    statusTxt.text = string.IsNullOrEmpty(polled.Message) ? "二维码已过期，请点击「重新配对」" : polled.Message;
                    yield break;
                }
                else if (polled.Status == "failed")
                {
                    statusTxt.text = string.IsNullOrEmpty(polled.Message) ? "登录已取消或失败，请点击「重新配对」" : polled.Message;
                    yield break;
                }
            }
            if (statusTxt) statusTxt.text = "二维码已过期，请点击「重新配对」";
        }

        IEnumerator LogoutLoungePluginRoutine(string pluginId, string title)
        {
            bool ok = false;
            string err = "";
            yield return Network.LoungeExternalClient.LogoutIdjPlugin(pluginId, (s, e) => { ok = s; err = e; });
            if (!ok)
            {
                Feedback(string.IsNullOrEmpty(err) ? $"退出 {title} 失败" : err);
                yield break;
            }
            bool hadCanQr = loungePluginAuth.TryGetValue(pluginId, out var prev) && prev != null && prev.CanQr;
            loungePluginAuth[pluginId] = new IdjPluginAuthProfile
            {
                PluginId = pluginId,
                PluginName = title,
                Supported = hadCanQr,
                CanQr = hadCanQr,
                LoggedIn = false
            };
            Network?.LoungeExternalClient?.ClearCache();
            State.Invalidate();
            EnsureLoungePluginAuthLoaded(pluginId, forceRefresh: true);
            if (visible && InLounge && header) { Clear(header); BuildToolbar(); }
            Reload();
            Feedback($"已退出 {title} 账号");
        }

        // ---------------- CloudDrive Direct Comic & Music Bridge ----------------

        sealed class CloudDriveDirectLoungeSource : ILoungeComicSource, ILoungeMusicSource
        {
            readonly CloudDriveEntry drive;
            readonly CloudDriveClient client;
            readonly List<LoungeFile> folderPages;
            public string Key => "cloud/" + (drive?.Id ?? "direct");
            public string Title => drive?.Name ?? "网盘";

            public CloudDriveDirectLoungeSource(CloudDriveEntry drive, CloudDriveClient client, List<LoungeFile> folderPages = null)
            {
                this.drive = drive;
                this.client = client;
                this.folderPages = folderPages;
            }

            public IEnumerator Browse(LoungeQuery query, Action<LoungeListing, string> done)
            {
                done(new LoungeListing(), "");
                yield break;
            }

            public IEnumerator Detail(LoungeItem item, Action<LoungeDetail, string> done)
            {
                done(new LoungeDetail { Title = item?.Title ?? Title }, "");
                yield break;
            }

            public IEnumerator Open(LoungeItem chapter, Action<LoungeChapter, string> done)
            {
                var result = new LoungeChapter { Mode = "auto" };
                string error = "";
                if (folderPages != null && folderPages.Count > 0)
                {
                    result.Pages.AddRange(folderPages);
                    done(result, "");
                    yield break;
                }
                if (chapter?.File == null)
                {
                    done(null, "无效的网盘漫画文件");
                    yield break;
                }
                LoungeFile archive = null;
                yield return chapter.File.Resolve((f, e) => { archive = f; error = e; });
                if (archive != null)
                {
                    yield return LoungeIO.Run(() => LoungeRules.ListPages(LoungeIO.OpenArchive(archive)),
                        (names, e) =>
                        {
                            error = e;
                            if (names != null)
                                foreach (string name in names) result.Pages.Add(archive.WithEntry(name));
                        });
                }
                if (result.Pages.Count == 0)
                    done(null, string.IsNullOrEmpty(error) ? "压缩包内未找到可读图片" : error);
                else
                    done(result, "");
            }

            public IEnumerator Save(LoungeItem chapter, int page, float ratio, bool finished) { yield break; }

            public IEnumerator Play(LoungeItem track, string quality, Action<LoungeSong, string> done)
            {
                if (track?.File == null) { done(null, "无效的网盘音频文件"); yield break; }
                yield return track.File.Resolve((audio, error) =>
                {
                    if (audio == null) { done(null, error); return; }
                    done(new LoungeSong
                    {
                        Audio = audio,
                        Title = track.Title,
                        Artist = track.Artist,
                        Album = track.Album,
                        Cover = track.Cover
                    }, "");
                });
            }

            public IEnumerator Lyrics(LoungeItem track, LoungeSong song, Action<LoungeLyrics> done)
            {
                if (track?.Lrc == null) { done(null); yield break; }
                LoungeFile file = null;
                yield return track.Lrc.Resolve((f, _) => file = f);
                if (file == null) { done(null); yield break; }
                yield return LoungeIO.Run(() =>
                {
                    using var reader = new StreamReader(new MemoryStream(LoungeIO.Bytes(file, false)), true);
                    return LoungeLyrics.Parse(reader.ReadToEnd());
                }, (lrc, _) => done(lrc));
            }
        }

        internal void OpenCloudDriveComicArchive(CloudDriveEntry drive, CatalogMedia clicked, IReadOnlyList<CatalogMedia> siblings)
        {
            if (drive == null || clicked == null) return;
            var source = new CloudDriveDirectLoungeSource(drive, Network.CloudClient);
            var archives = new List<CatalogMedia>();
            if (siblings != null)
                foreach (var s in siblings)
                    if (s != null && s.Group != RemoteMediaRules.CloudDriveFolderGroup && LoungeRules.IsArchive(s.Title))
                        archives.Add(s);
            if (!archives.Contains(clicked)) archives.Add(clicked);

            var chapters = new List<LoungeItem>(archives.Count);
            LoungeItem target = null;
            for (int i = 0; i < archives.Count; i++)
            {
                var m = archives[i];
                var ch = new LoungeItem
                {
                    Kind = LoungeKind.Chapter,
                    Source = source,
                    Id = cloudBrowser.CurrentId ?? "",
                    Route = "cloud",
                    Episode = m.Value,
                    Index = i,
                    Title = Path.GetFileNameWithoutExtension(m.Title ?? ""),
                    File = new LoungeFile { Name = m.Title, Id = m.Value, Size = m.FileBytes, Cloud = m, Client = Network.CloudClient }
                };
                chapters.Add(ch);
                if (ReferenceEquals(m, clicked) || m.Value == clicked.Value) target = ch;
            }
            if (target != null) OpenComicChapter(chapters, target);
        }

        internal void OpenCloudDriveComicImages(CloudDriveEntry drive, IReadOnlyList<CatalogMedia> images, CatalogMedia clicked = null)
        {
            if (drive == null || images == null || images.Count == 0) return;
            var pageFiles = new List<LoungeFile>(images.Count);
            int startPage = -1;
            for (int i = 0; i < images.Count; i++)
            {
                var m = images[i];
                pageFiles.Add(new LoungeFile { Name = m.Title, Id = m.Value, Size = m.FileBytes, Cloud = m, Client = Network.CloudClient });
                if (clicked != null && (ReferenceEquals(m, clicked) || m.Value == clicked.Value))
                    startPage = i;
            }
            var source = new CloudDriveDirectLoungeSource(drive, Network.CloudClient, pageFiles);
            string folderTitle = cloudBrowser.IsRoot ? drive.Name : cloudBrowser.Caption;
            var chapter = new LoungeItem
            {
                Kind = LoungeKind.Chapter,
                Source = source,
                Id = drive.Id + ":" + (cloudBrowser.CurrentId ?? ""),
                Route = "cloud_images",
                Episode = cloudBrowser.CurrentId ?? "root",
                Index = 0,
                Title = folderTitle
            };
            OpenComicChapter(new List<LoungeItem> { chapter }, chapter, resume: startPage < 0, end: false, explicitStartPage: startPage);
        }

        internal void PlayCloudDriveAudio(CloudDriveEntry drive, CatalogMedia clicked, IReadOnlyList<CatalogMedia> siblings)
        {
            if (drive == null || clicked == null) return;
            var source = new CloudDriveDirectLoungeSource(drive, Network.CloudClient);
            var audios = new List<CatalogMedia>();
            if (siblings != null)
                foreach (var s in siblings)
                    if (s != null && s.Group != RemoteMediaRules.CloudDriveFolderGroup && LoungeRules.IsMusic(s.Title))
                        audios.Add(s);
            if (!audios.Contains(clicked)) audios.Add(clicked);

            string folderKey = cloudBrowser.CurrentId ?? "";
            var folderCoverMedia = Network.CloudClient.TryGetFolderCoverMedia(drive.Id, folderKey);
            LoungeFile folderCover = folderCoverMedia != null
                ? new LoungeFile { Name = folderCoverMedia.Title, Id = folderCoverMedia.Value, Cloud = folderCoverMedia, Client = Network.CloudClient }
                : null;
            string albumName = cloudBrowser.IsRoot ? drive.Name : cloudBrowser.Caption;

            var tracks = new List<LoungeItem>(audios.Count);
            LoungeItem target = null;
            for (int i = 0; i < audios.Count; i++)
            {
                var m = audios[i];
                var lrcMedia = Network.CloudClient.TryGetSidecarLyricsMedia(drive.Id, folderKey, m.Title);
                var tr = new LoungeItem
                {
                    Kind = LoungeKind.Track,
                    Source = source,
                    Id = m.Value,
                    Index = i,
                    Title = Path.GetFileNameWithoutExtension(m.Title ?? ""),
                    Artist = drive.Name,
                    Album = albumName,
                    File = new LoungeFile { Name = m.Title, Id = m.Value, Size = m.FileBytes, Cloud = m, Client = Network.CloudClient },
                    Cover = folderCover,
                    Lrc = lrcMedia != null ? new LoungeFile { Name = lrcMedia.Title, Id = lrcMedia.Value, Cloud = lrcMedia, Client = Network.CloudClient } : null
                };
                tracks.Add(tr);
                if (ReferenceEquals(m, clicked) || m.Value == clicked.Value) target = tr;
            }
            if (target != null)
            {
                LoungeAudioController.Ensure(Network).PlayQueue(tracks, target);
                Feedback("正在播放：" + target.Label);
            }
        }

        sealed class DeviceDirectLoungeSource : ILoungeComicSource, ILoungeMusicSource
        {
            readonly List<LoungeFile> directPages;
            public string Key => "device_folder";
            public string Title => "头显本地";
            public DeviceDirectLoungeSource(List<LoungeFile> pages = null) => directPages = pages;

            public IEnumerator Browse(LoungeQuery query, Action<LoungeListing, string> done) { done(new LoungeListing(), ""); yield break; }
            public IEnumerator Detail(LoungeItem item, Action<LoungeDetail, string> done) { done(new LoungeDetail { Title = item?.Title ?? "" }, ""); yield break; }

            public IEnumerator Open(LoungeItem chapter, Action<LoungeChapter, string> done)
            {
                if (directPages != null)
                {
                    var ch = new LoungeChapter { Mode = "auto" };
                    ch.Pages.AddRange(directPages);
                    done(ch, "");
                    yield break;
                }
                var result = new LoungeChapter { Mode = "auto" };
                string error = "";
                if (chapter?.File != null)
                {
                    yield return LoungeIO.Run(() => LoungeRules.ListPages(LoungeIO.OpenArchive(chapter.File)),
                        (names, e) =>
                        {
                            error = e;
                            if (names != null)
                                foreach (string name in names) result.Pages.Add(chapter.File.WithEntry(name));
                        });
                }
                done(result.Pages.Count > 0 ? result : null, result.Pages.Count > 0 ? "" : (string.IsNullOrEmpty(error) ? "这个漫画包里没有可读取的图片" : error));
            }

            public IEnumerator Save(LoungeItem chapter, int page, float ratio, bool finished) { yield break; }

            public IEnumerator Play(LoungeItem track, string quality, Action<LoungeSong, string> done)
            {
                if (track?.File == null || string.IsNullOrEmpty(track.File.Url)) { done(null, "音频地址无效"); yield break; }
                done(new LoungeSong
                {
                    Audio = track.File,
                    Title = track.Title,
                    Artist = track.Artist,
                    Album = track.Album,
                    Cover = track.Cover
                }, "");
                yield break;
            }

            public IEnumerator Lyrics(LoungeItem track, LoungeSong song, Action<LoungeLyrics> done)
            {
                if (track?.Lrc == null || string.IsNullOrEmpty(track.Lrc.Url)) { done(null); yield break; }
                yield return LoungeIO.Run(() =>
                {
                    using var reader = new StreamReader(new MemoryStream(LoungeIO.Bytes(track.Lrc, false)), true);
                    return LoungeLyrics.Parse(reader.ReadToEnd());
                }, (lrc, _) => done(lrc));
            }
        }

        static LoungeFile BuildDeviceLoungeFile(CatalogMedia media)
        {
            string url = !string.IsNullOrEmpty(media.DeviceFilePath)
                ? media.DeviceFilePath
                : (!string.IsNullOrEmpty(media.DeviceContentUri) ? media.DeviceContentUri : (media.Uri ?? ""));
            return new LoungeFile { Name = media.Title, Id = media.Uri, Url = url, Size = media.FileBytes };
        }

        internal void OpenDeviceComicArchive(CatalogMedia clicked, IReadOnlyList<CatalogMedia> siblings)
        {
            if (clicked == null) return;
            var source = new DeviceDirectLoungeSource();
            var archives = new List<CatalogMedia>();
            if (siblings != null)
                foreach (var s in siblings)
                    if (s != null && string.IsNullOrEmpty(s.Group) && LoungeRules.IsArchive(s.Title))
                        archives.Add(s);
            if (!archives.Exists(a => a.Key == clicked.Key)) archives.Add(clicked);
            archives.Sort((a, b) => LoungeRules.Natural(a.Title ?? "", b.Title ?? ""));

            var chapters = new List<LoungeItem>(archives.Count);
            LoungeItem target = null;
            for (int i = 0; i < archives.Count; i++)
            {
                var m = archives[i];
                var ch = new LoungeItem
                {
                    Kind = LoungeKind.Chapter,
                    Source = source,
                    Id = "device:" + (m.Author ?? ""),
                    Route = "device_archive",
                    Episode = m.Uri,
                    Index = i,
                    Title = Path.GetFileNameWithoutExtension(m.Title ?? ""),
                    File = BuildDeviceLoungeFile(m)
                };
                chapters.Add(ch);
                if (ReferenceEquals(m, clicked) || m.Key == clicked.Key) target = ch;
            }
            if (target != null) OpenComicChapter(chapters, target);
        }

        internal void OpenDeviceComicImages(IReadOnlyList<CatalogMedia> images, string folderTitle, string folderKey, CatalogMedia clicked = null)
        {
            if (images == null || images.Count == 0) return;
            var sorted = new List<CatalogMedia>(images);
            sorted.Sort((a, b) => LoungeRules.Natural(a.Title ?? "", b.Title ?? ""));

            var pageFiles = new List<LoungeFile>(sorted.Count);
            int startPage = -1;
            for (int i = 0; i < sorted.Count; i++)
            {
                var m = sorted[i];
                pageFiles.Add(BuildDeviceLoungeFile(m));
                if (clicked != null && (ReferenceEquals(m, clicked) || m.Key == clicked.Key))
                    startPage = i;
            }
            var source = new DeviceDirectLoungeSource(pageFiles);
            var chapter = new LoungeItem
            {
                Kind = LoungeKind.Chapter,
                Source = source,
                Id = "device_images:" + (folderKey ?? "root"),
                Route = "device_images",
                Episode = folderKey ?? "root",
                Index = 0,
                Title = string.IsNullOrWhiteSpace(folderTitle) ? "头显本地" : folderTitle
            };
            OpenComicChapter(new List<LoungeItem> { chapter }, chapter, resume: startPage < 0, end: false, explicitStartPage: startPage);
        }

        internal void PlayDeviceAudio(CatalogMedia clicked, IReadOnlyList<CatalogMedia> siblings, string albumTitle)
        {
            if (clicked == null) return;
            var source = new DeviceDirectLoungeSource();
            var audios = new List<CatalogMedia>();
            if (siblings != null)
                foreach (var s in siblings)
                    if (s != null && string.IsNullOrEmpty(s.Group) && LoungeRules.IsMusic(s.Title))
                        audios.Add(s);
            if (!audios.Exists(a => a.Key == clicked.Key)) audios.Add(clicked);
            audios.Sort((a, b) => LoungeRules.Natural(a.Title ?? "", b.Title ?? ""));

            LoungeFile folderCover = null;
            var folderPhotos = deviceBrowser.GetAllCurrentFolderMediaByKind(DeviceMediaKind.Photo);
            for (int i = 0; i < folderPhotos.Count; i++)
            {
                string n = (folderPhotos[i].Title ?? "").Trim();
                if (n.Equals("cover.jpg", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("folder.jpg", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("cover.png", StringComparison.OrdinalIgnoreCase))
                {
                    folderCover = BuildDeviceLoungeFile(folderPhotos[i]);
                    break;
                }
            }

            var tracks = new List<LoungeItem>(audios.Count);
            LoungeItem target = null;
            for (int i = 0; i < audios.Count; i++)
            {
                var m = audios[i];
                LoungeFile lrc = null;
                if (!string.IsNullOrEmpty(m.DeviceLrcPath))
                {
                    lrc = new LoungeFile { Name = Path.GetFileName(m.DeviceLrcPath), Id = m.DeviceLrcPath, Url = m.DeviceLrcPath };
                }
                else if (!string.IsNullOrEmpty(m.DeviceFilePath))
                {
                    string candidate = Path.ChangeExtension(m.DeviceFilePath, ".lrc");
                    if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                        lrc = new LoungeFile { Name = Path.GetFileName(candidate), Id = candidate, Url = candidate };
                }
                var tr = new LoungeItem
                {
                    Kind = LoungeKind.Track,
                    Source = source,
                    Id = m.Uri,
                    Index = i,
                    Title = Path.GetFileNameWithoutExtension(m.Title ?? ""),
                    Artist = "头显本地",
                    Album = string.IsNullOrWhiteSpace(albumTitle) ? "头显本地" : albumTitle,
                    File = BuildDeviceLoungeFile(m),
                    Cover = folderCover,
                    Lrc = lrc
                };
                tracks.Add(tr);
                if (ReferenceEquals(m, clicked) || m.Key == clicked.Key) target = tr;
            }
            if (target != null)
            {
                LoungeAudioController.Ensure(Network).PlayQueue(tracks, target);
                Feedback("正在播放：" + target.Label);
            }
        }
    }
}
