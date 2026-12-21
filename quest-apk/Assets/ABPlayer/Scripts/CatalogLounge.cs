using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        readonly Dictionary<string, LoungeItem> loungeItemMap = new(StringComparer.Ordinal);
        readonly Stack<(string folder, string name)> loungeLocalStack = new();
        List<ExternalFilterGroup> loungeFilters = new();

        bool loungeMusicMode;
        bool loungeLocalMode;
        bool loungeModesLoaded;
        bool loungeChannelsLoaded;
        bool loungePendingAuthRefresh;
        int loungeEndpointVersion = -1;
        int loungeDetailVersion;
        int loungeDetailRouteIdx;
        int loungeDetailPage;
        string loungeChannelId = "";
        string loungeLocalFolder = "";
        string loungeLocalName = "";
        LoungeFiles loungeLocalSource;
        LoungeComicReader comicReader;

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
            loungeMusicMode = true;
            loungeLocalMode = false;
            ResetLoungeChannelsAndFilters();
            if (Source != LoungeSourceId || InTasks) Navigate(LoungeSourceId);
            else Reload();
        }

        public void OpenLoungeComic()
        {
            loungeMusicMode = false;
            loungeLocalMode = false;
            ResetLoungeChannelsAndFilters();
            if (Source != LoungeSourceId || InTasks) Navigate(LoungeSourceId);
            else Reload();
        }

        void CleanupLoungeState()
        {
            loungeDetailVersion++;
            if (comicReader) comicReader.ToolbarChanged -= OnComicReaderToolbarChanged;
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

        void ResetLoungeChannelsAndFilters()
        {
            loungeChannels.Clear();
            loungeChannelId = "";
            loungeChannelsLoaded = false;
            loungeFilters.Clear();
            loungeSelections.Clear();
        }

        void ResetLoungeBrowseState()
        {
            loungeDetailVersion++;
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
            if (forceMetadata)
            {
                loungeModesLoaded = false;
                loungeChannelsLoaded = false;
                loungeChannels.Clear();
                loungeFilters.Clear();
                Network?.LoungeExternalClient?.ClearCache();
            }
            Reload();
        }

        void SelectLoungeCategory(bool musicMode)
        {
            if (loungeMusicMode == musicMode && !loungeLocalMode) return;
            loungeMusicMode = musicMode;
            loungeLocalMode = false;
            ResetLoungeChannelsAndFilters();
            State.Search = "";
            State.Invalidate();
            ConfigureBrowserCells();
            Show();
        }

        void ToggleLoungeLocalMode(bool enableLocal)
        {
            if (loungeLocalMode == enableLocal) return;
            loungeLocalMode = enableLocal;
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
            if (string.IsNullOrEmpty(channelId) || channelId == loungeChannelId) return;
            loungeChannelId = channelId;
            loungeFilters.Clear();
            loungeSelections.Clear();
            State.Search = "";
            State.Invalidate();
            Show();
        }

        void SelectLoungeFilter(string key, string value)
        {
            ClosePopup();
            loungeSelections[key] = value;
            State.Invalidate();
            Show();
        }

        bool DismissLoungeOverlay()
        {
            if (!visible || !InLounge) return false;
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
            At(header, "下章", () => comicReader.AdjacentChapter(1), r - 82f, y, 82f, height); r -= 82f + gap;
            At(header, "下一页", () => comicReader.TurnPage(1), r - 96f, y, 96f, height); r -= 96f + gap;

            string chapName = comicReader.ActiveChapter?.Label ?? "";
            string titleStr = $"{comicReader.CurrentPage + 1} / {Math.Max(1, comicReader.TotalPages)}" +
                (string.IsNullOrEmpty(chapName) ? "" : "  ·  " + chapName);
            var infoTxt = PanelText(header, "ComicPageInfo", titleStr, Style.labelSize, Style.ink, true);
            infoTxt.textWrappingMode = TextWrappingModes.NoWrap;
            infoTxt.overflowMode = SafeEllipsis(infoTxt.font);
            Box(infoTxt.rectTransform, left, y, Mathf.Max(100f, r - left), height);
        }

        void BuildLoungeToolbar(float y, float height, float reserve)
        {
            var store = Network.ExternalSources;
            var ep = store.ActiveEndpoint;
            float left = Style.inset;
            float right = Style.panel.x - Style.inset - reserve;
            float gap = 12f;
            float row2Y = 105f;
            bool showFilters = !loungeLocalMode && loungeFilters.Count > 0 && string.IsNullOrEmpty(State.Search);
            Presentation.SetHeaderHeight(Style.localHeader + (showFilters ? height + 14f : 0f));

            // Row 1: 漫画 / 音乐 + endpoint picker + 本机目录 + search box.
            At(header, "漫画", () => SelectLoungeCategory(false), left, y, 102f, height, !loungeMusicMode);
            left += 102f + gap;
            At(header, "音乐", () => SelectLoungeCategory(true), left, y, 102f, height, loungeMusicMode);
            left += 102f + gap;

            if (store.HasAnyEndpoint && ep != null)
            {
                bool multiEp = store.Endpoints.Count > 1;
                string epLabel = ep.Name;
                float epW = Mathf.Clamp(epLabel.Length * Style.labelSize * 0.9f + (multiEp ? 52f : 36f), 118f, 220f);
                var epBtn = At(header, epLabel, () =>
                {
                    if (loungeLocalMode) ToggleLoungeLocalMode(false);
                    else if (multiEp) OpenExternalEndpointMenu();
                }, left, y, epW, height, !loungeLocalMode);
                if (multiEp && Style.dropdownChevron) AddDropdownChevron(epBtn, epW);
                left += epW + gap;
            }

            At(header, "本机目录", () => ToggleLoungeLocalMode(!loungeLocalMode), left, y, 124f, height, loungeLocalMode);
            left += 124f + gap;

            float searchW = Mathf.Min(430f, Mathf.Max(260f, right - left - 12f));
            float searchX = right - searchW;
            search = Input(header, State.Search,
                loungeMusicMode ? "搜索音乐、歌手或歌单" : "搜索漫画关键词", Style, OnSearchSubmitted);
            Box((RectTransform)search.transform, searchX, Style.toolbarCenterY - Style.searchSize.y * 0.5f, searchW, Style.searchSize.y);
            if (!string.IsNullOrEmpty(State.Search))
            {
                var clearBtn = PillButton(search.transform, "×", () => { State.Search = ""; Reload(); }, Style, false, true, 20f);
                clearBtn.name = "清除搜索";
                var cr = (RectTransform)clearBtn.transform;
                cr.anchorMin = cr.anchorMax = cr.pivot = new Vector2(1f, 0.5f);
                cr.anchoredPosition = new Vector2(-64f, 0f);
                cr.sizeDelta = new Vector2(40f, 40f);
            }
            Presentation.SetCancelPosition((RectTransform)search.transform);

            // Row 2: Right-side Refresh & Plugin Subscription/Login buttons.
            float r2Right = right;
            At(header, "刷新", () => RefreshLounge(forceMetadata: true), r2Right - 96f, row2Y, 96f, height);
            r2Right -= 108f;

            if (!loungeLocalMode && ep != null && ep.HasAuthUi)
            {
                var activeMode = CurrentLoungeMode();
                At(header, "订阅 / 插件", () =>
                {
                    if (Network.ExternalSources.LaunchLocalAuth(ep, activeMode?.Id ?? ""))
                    {
                        loungePendingAuthRefresh = true;
                        Feedback("正在打开插件管理，返回后将自动刷新源列表…");
                    }
                }, r2Right - 138f, row2Y, 138f, height);
                r2Right -= 150f;
            }

            // Row 2 Left: Search banner / Local breadcrumb / Explicit multi-source channel tabs.
            float r2Left = Style.inset;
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
                    At(header, "上一级", () =>
                    {
                        var prev = loungeLocalStack.Pop();
                        loungeLocalFolder = prev.folder;
                        loungeLocalName = prev.name;
                        Reload();
                    }, r2Left, row2Y, 108f, height);
                    r2Left += 120f;
                    At(header, "根目录", () =>
                    {
                        loungeLocalStack.Clear();
                        loungeLocalFolder = "";
                        loungeLocalName = "";
                        Reload();
                    }, r2Left, row2Y, 108f, height);
                    r2Left += 120f;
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

            // Explicit horizontal source/channel tabs (identical UX to CatalogExternal!).
            if (loungeChannels.Count > 0)
            {
                float moreReserve = 136f + 12f;
                int shown = 0;
                for (int i = 0; i < loungeChannels.Count; i++)
                {
                    var ch = loungeChannels[i];
                    string lbl = ch.DisplayName;
                    float w = Mathf.Clamp(lbl.Length * Style.labelSize + 32f, 84f, 210f);
                    bool needMore = i < loungeChannels.Count - 1 && r2Left + w + moreReserve > r2Right;
                    if (needMore || r2Left + w > r2Right) break;
                    string captured = ch.Id;
                    At(header, lbl, () => SelectLoungeChannel(captured), r2Left, row2Y, w, height, captured == loungeChannelId);
                    r2Left += w + 12f;
                    shown++;
                }
                if (shown < loungeChannels.Count)
                {
                    var opts = loungeChannels.Select(c => (c.Id, c.DisplayName)).ToArray();
                    bool selectedHidden = loungeChannels.FindIndex(c => c.Id == loungeChannelId) >= shown;
                    string moreLbl = selectedHidden ? (CurrentLoungeChannel()?.DisplayName ?? "更多源") : $"更多源({loungeChannels.Count})";
                    float mw = Mathf.Clamp(moreLbl.Length * Style.labelSize + 44f, 118f, 186f);
                    var moreBtn = At(header, moreLbl, () => Choose(
                        loungeMusicMode ? "切换音乐源" : "切换漫画源", opts, loungeChannelId,
                        id => { ClosePopup(); SelectLoungeChannel(id); }), r2Left, row2Y, mw, height, selectedHidden);
                    if (Style.dropdownChevron) AddDropdownChevron(moreBtn, mw);
                }
            }
            else if (State.Loading)
            {
                var ltxt = PanelText(header, "LoungeLoading", "正在读取来源列表…", Style.labelSize, Style.muted);
                Box(ltxt.rectTransform, r2Left, row2Y, Mathf.Max(140f, r2Right - r2Left), height);
            }
            else
            {
                string hint = ep == null
                    ? "未检测到外部插件，请安装 i短剧插件或切换到「本机目录」"
                    : (loungeMusicMode ? "当前插件暂无音乐源，请点右侧「订阅 / 插件」导入或启用" : "当前插件暂无漫画源，请点右侧「订阅 / 插件」导入或启用");
                var htxt = PanelText(header, "LoungeHint", hint, Style.smallSize, Style.muted);
                Box(htxt.rectTransform, r2Left, row2Y, Mathf.Max(140f, r2Right - r2Left), height);
            }

            // Row 3: Direct clickable filter pills (e.g., 推荐歌单 / 官方榜单 / 每日推荐 / 私人 FM).
            if (showFilters) BuildLoungeFilters(row2Y + height + 14f, height, right);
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
            if (!appending) loungeItemMap.Clear();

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
                    localPage.Items.Add(WrapLoungeItem(item));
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

            if (!loungeModesLoaded)
            {
                List<ExternalModeInfo> modes = null;
                string mErr = "";
                yield return client.FetchModes(forceRefresh: true, (list, e) => { modes = list; mErr = e; });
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
                if (needToolbarRebuild && visible && InLounge && header) { Clear(header); BuildToolbar(); }
                done?.Invoke(new CatalogPage { Message = loungeMusicMode ? "当前插件未提供音乐模式，请点「订阅 / 插件」导入音乐源" : "当前插件未提供漫画模式，请点「订阅 / 插件」导入漫画源" });
                yield break;
            }
            if (!activeMode.Ready)
            {
                if (needToolbarRebuild && visible && InLounge && header) { Clear(header); BuildToolbar(); }
                done?.Invoke(new CatalogPage { Message = activeMode.NeedsLogin ? "请点击「订阅 / 插件」导入或启用源后刷新" : "来源尚未就绪，请点刷新重试" });
                yield break;
            }

            var provider = new Provider(client, activeMode);
            string queryText = (state.Search ?? "").Trim();

            if (!loungeChannelsLoaded && !appending)
            {
                List<ExternalChannelTab> chs = null;
                string cErr = "";
                yield return client.FetchChannels(activeMode.Id, forceRefresh: true, (list, e) => { chs = list; cErr = e; });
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
                    if (needToolbarRebuild && visible && InLounge && header) { Clear(header); BuildToolbar(); }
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
                outPage.Items.Add(WrapLoungeItem(item, card.Cover));
            }

            if (visible && InLounge && !appending && header && !popover && (!search || !search.isFocused) && (needToolbarRebuild || loungeChannels.Count == 0))
            {
                Clear(header);
                BuildToolbar();
            }
            done?.Invoke(outPage);
        }

        CatalogMedia WrapLoungeItem(LoungeItem item, string rawCoverUrl = null)
        {
            string uri = "lounge:" + item.Kind + ":" + (item.Source?.Key ?? "local") + ":" + (item.Id ?? item.Title ?? Guid.NewGuid().ToString("N"));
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
            loungeItemMap[media.CanonicalKey] = item;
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
                var tracks = new List<LoungeItem>();
                foreach (var m in State.Items)
                    if (m != null && loungeItemMap.TryGetValue(m.CanonicalKey, out var li) && li.Kind == LoungeKind.Track)
                        tracks.Add(li);
                if (tracks.Count == 0) tracks.Add(item);
                LoungeAudioController.Ensure(Network).PlayQueue(tracks, item);
                Feedback("正在播放：" + item.Label);
                return;
            }
            if (item.Kind == LoungeKind.Chapter)
            {
                OpenComicChapter(new List<LoungeItem> { item }, item);
                return;
            }

            // Comic or Music Playlist/Album -> load detail inside main-panel Popup!
            var panel = Popup(item.Label, 140f);
            int ver = ++loungeDetailVersion;
            var loading = PanelText(panel, "Loading",
                item.Kind == LoungeKind.Album ? $"正在读取「{item.Label}」曲目列表…" : $"正在读取「{item.Label}」章节目录…",
                Style.labelSize, Style.muted);
            Box(loading.rectTransform, 24f, 20f, panel.rect.width - 180f, 50f);
            StartCoroutine(LoadLoungeDetailRoutine(item, ver));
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
            if (item.Kind == LoungeKind.Album)
            {
                loungeDetailPage = 0;
                RenderLoungePlaylistPopup(detail, item.Label);
            }
            else
            {
                int resumeIdx = ResolveComicResumeIndex(detail, loungeDetailRouteIdx, saved);
                loungeDetailPage = Mathf.Max(0, resumeIdx / 32);
                RenderLoungeComicDetailPopup(detail, item.Label, saved);
            }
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

        void RenderLoungePlaylistPopup(LoungeDetail detail, string fallbackTitle)
        {
            const int perPage = 16;
            const int cols = 2;
            var items = detail.Routes[0].items;
            int total = items.Count;
            int totalPages = Math.Max(1, Mathf.CeilToInt(total / (float)perPage));
            loungeDetailPage = Mathf.Clamp(loungeDetailPage, 0, totalPages - 1);
            int start = loungeDetailPage * perPage;
            int count = Mathf.Min(perPage, total - start);
            int rows = Mathf.Max(1, Mathf.CeilToInt(count / (float)cols));

            float y = 78f;
            float gridH = rows * 58f;
            float footH = 68f;
            float totalH = y + gridH + footH + 16f;

            string heading = !string.IsNullOrEmpty(detail.Title) ? detail.Title : fallbackTitle;
            var panel = Popup(heading, totalH);
            float innerW = panel.rect.width - 48f;
            var titleTxt = PanelText(panel, "Title", $"{heading}   ·   共 {total} 首曲目", Style.headingSize, Style.ink);
            titleTxt.font = Style.cardTemplate.Title.font;
            Box(titleTxt.rectTransform, 24f, 12f, innerW - 140f, 52f);

            var audioCtrl = LoungeAudioController.Ensure(Network);
            float cellPitch = innerW / cols;
            float cellW = cellPitch - 14f;
            for (int i = 0; i < count; i++)
            {
                int idx = start + i;
                var tr = items[idx];
                bool isPlaying = audioCtrl && ReferenceEquals(audioCtrl.Track, tr);
                string tag = tr.Entitlement == "preview" ? " [试听]" : "";
                string artist = string.IsNullOrWhiteSpace(tr.Artist) ? "" : " · " + tr.Artist;
                string lbl = $"{idx + 1:00}  {tr.Label}{artist}{tag}";
                var btn = At(panel, lbl, () =>
                {
                    audioCtrl.PlayQueue(items, tr);
                    ClosePopup();
                    Feedback("正在播放：" + tr.Label);
                }, 24f + (i % cols) * cellPitch, y + (i / cols) * 58f, cellW, 48f, isPlaying);
                var txt = btn.GetComponentInChildren<TMP_Text>(true);
                if (txt)
                {
                    txt.alignment = TextAlignmentOptions.MidlineLeft;
                    txt.rectTransform.offsetMin = new Vector2(16f, 0f);
                    txt.rectTransform.offsetMax = new Vector2(-16f, 0f);
                }
            }

            float footY = totalH - 66f;
            if (total > 0)
                At(panel, "▶ 播放全部", () =>
                {
                    audioCtrl.PlayQueue(items, items[0]);
                    ClosePopup();
                    Feedback("开始播放歌单：" + heading);
                }, 24f, footY, 180f, 48f, true);
            if (totalPages > 1)
            {
                if (loungeDetailPage > 0)
                    At(panel, "上一页", () => { loungeDetailPage--; RenderLoungePlaylistPopup(detail, fallbackTitle); }, panel.rect.width - 372f, footY, 112f, 48f);
                var pg = PanelText(panel, "TrPage", $"{start + 1}-{start + count} / {total}", Style.smallSize, Style.muted, true);
                Box(pg.rectTransform, panel.rect.width - 256f, footY, 116f, 48f);
                if (loungeDetailPage + 1 < totalPages)
                    At(panel, "下一页", () => { loungeDetailPage++; RenderLoungePlaylistPopup(detail, fallbackTitle); }, panel.rect.width - 136f, footY, 112f, 48f);
            }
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
            var sorted = new List<CatalogMedia>(images);
            sorted.Sort((a, b) => LoungeRules.Natural(a.Title ?? "", b.Title ?? ""));

            var pageFiles = new List<LoungeFile>(sorted.Count);
            int startPage = -1;
            for (int i = 0; i < sorted.Count; i++)
            {
                var m = sorted[i];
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
            audios.Sort((a, b) => LoungeRules.Natural(a.Title ?? "", b.Title ?? ""));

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
    }
}
