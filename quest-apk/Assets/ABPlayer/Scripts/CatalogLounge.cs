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
        readonly Dictionary<string, ComicFavoriteEntry> loungeFavItemMap = new(StringComparer.Ordinal);
        readonly Dictionary<string, IdjPluginAuthProfile> loungePluginAuth = new(StringComparer.Ordinal);
        readonly HashSet<string> loungePluginAuthFetching = new(StringComparer.Ordinal);
        readonly Stack<(string folder, string name)> loungeLocalStack = new();
        List<ExternalFilterGroup> loungeFilters = new();

        ComicFavoriteStore comicFavorites;
        bool loungeMusicMode;
        bool loungeLocalMode;
        bool loungeBiliMode;
        bool loungeComicFavMode;
        bool loungeInitialSourceRestored;
        string loungePrevComicSource = "";
        bool loungeModesLoaded;
        bool loungeChannelsLoaded;
        bool loungeChannelsSummaryFetching;
        int loungeChannelsSummarySeq;
        bool loungeMetadataFailed;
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
        internal int ComicFavoritesCount => ComicFavorites.Count;
        ComicFavoriteStore ComicFavorites => comicFavorites ??= new ComicFavoriteStore(Network?.Connections?.IsPreview == true);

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
            loungeComicFavMode = false;
            loungeInitialSourceRestored = true;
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
            loungeComicFavMode = false;
            loungeInitialSourceRestored = true;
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
            loungeChannelsSummaryFetching = false;
            loungeChannelsSummarySeq++;
            loungeMetadataFailed = false;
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
            if (forceMetadata && !loungeBiliMode && !loungeComicFavMode)
            {
                ClearLoungePluginAuthCache();
                loungeModesLoaded = false;
                loungeChannelsLoaded = false;
                loungeChannelsSummaryFetching = false;
                loungeChannelsSummarySeq++;
                loungeMetadataFailed = false;
                loungeForceMetadataRefresh = true;
                loungeChannels.Clear();
                loungeFilters.Clear();
                Network?.LoungeExternalClient?.ClearCache();
            }
            else if (forceMetadata && Network?.ExternalSources?.HasAnyEndpoint == true)
            {
                loungeAuthVersion++;
                loungeModesLoaded = false;
                loungeChannelsLoaded = false;
                loungeChannelsSummaryFetching = false;
                loungeChannelsSummarySeq++;
                loungeMetadataFailed = false;
                loungeChannels.Clear();
                Network?.LoungeExternalClient?.ClearCache();
                EnsureLoungeOnlineChannelsSummary(forceRefresh: true);
            }
            Reload();
        }

        bool HasRow3LoungeFilters()
        {
            if (loungeFilters == null) return false;
            for (int i = 0; i < loungeFilters.Count; i++)
            {
                var g = loungeFilters[i];
                if (g != null && g.Options != null && g.Options.Count > 0)
                    return true;
            }
            return false;
        }

        bool IsLoungeOnlineMetadataPending()
        {
            var mode = CurrentLoungeMode();
            return LoungeRules.IsOnlineMetadataPending(
                Network?.ExternalSources?.ActiveEndpoint != null,
                loungeModesLoaded,
                mode != null && mode.Ready,
                loungeChannelsLoaded,
                loungeMetadataFailed);
        }

        void EnsureLoungeOnlineChannelsSummary(bool forceRefresh = false)
        {
            if (Network?.ExternalSources == null || !Network.ExternalSources.HasAnyEndpoint) return;
            if (!forceRefresh && (loungeChannelsLoaded || loungeChannelsSummaryFetching)) return;
            var mode = loungeModesLoaded && !forceRefresh ? CurrentLoungeMode() : null;
            if (!forceRefresh && loungeModesLoaded && (mode == null || !mode.Ready)) return;
            loungeMetadataFailed = false;
            loungeChannelsSummaryFetching = true;
            int summarySeq = ++loungeChannelsSummarySeq;
            StartCoroutine(FetchLoungeOnlineChannelsSummaryRoutine(forceRefresh, loungeMusicMode, loungeAuthVersion, summarySeq));
        }

        IEnumerator FetchLoungeOnlineChannelsSummaryRoutine(bool forceRefresh, bool musicSnapshot, int authVer, int summarySeq)
        {
            var client = Network?.LoungeExternalClient;
            if (client == null)
            {
                if (summarySeq == loungeChannelsSummarySeq) loungeChannelsSummaryFetching = false;
                yield break;
            }

            if (!loungeModesLoaded || forceRefresh)
            {
                List<ExternalModeInfo> modes = null;
                string mErr = "";
                yield return client.FetchModes(forceRefresh, (list, e) => { modes = list; mErr = e; });
                if (summarySeq != loungeChannelsSummarySeq || authVer != loungeAuthVersion || musicSnapshot != loungeMusicMode)
                {
                    if (summarySeq == loungeChannelsSummarySeq) loungeChannelsSummaryFetching = false;
                    yield break;
                }
                if (string.IsNullOrEmpty(mErr))
                {
                    loungeModes.Clear();
                    if (modes != null) loungeModes.AddRange(modes);
                    loungeModesLoaded = true;
                    loungeMetadataFailed = false;
                }
                else
                {
                    loungeMetadataFailed = true;
                }
            }

            var activeMode = loungeModesLoaded ? CurrentLoungeMode() : null;
            if (activeMode != null && activeMode.Ready && (!loungeChannelsLoaded || forceRefresh))
            {
                List<ExternalChannelTab> chs = null;
                string cErr = "";
                yield return client.FetchChannels(activeMode.Id, forceRefresh, (list, e) => { chs = list; cErr = e; });
                if (summarySeq != loungeChannelsSummarySeq || authVer != loungeAuthVersion || musicSnapshot != loungeMusicMode)
                {
                    if (summarySeq == loungeChannelsSummarySeq) loungeChannelsSummaryFetching = false;
                    yield break;
                }
                if (string.IsNullOrEmpty(cErr))
                {
                    loungeChannels.Clear();
                    if (chs != null) loungeChannels.AddRange(chs);
                    ApplyLoungeChannelOrder();
                    if (loungeChannels.Count > 0 && !loungeChannels.Any(c => c.Id == loungeChannelId))
                        loungeChannelId = loungeChannels[0].Id;
                    loungeChannelsLoaded = true;
                    loungeMetadataFailed = false;
                }
                else
                {
                    loungeMetadataFailed = true;
                }
            }

            if (summarySeq == loungeChannelsSummarySeq) loungeChannelsSummaryFetching = false;
            if (visible && InLounge && header && !popover)
                RebuildToolbarOrDefer();
        }

        string CurrentNonFavComicSourceId() =>
            loungeLocalMode ? "__local__"
                : (loungeChannels.Count > 0 && !string.IsNullOrEmpty(loungeChannelId) ? loungeChannelId : "__online__");

        void SelectLoungeCategory(bool musicMode)
        {
            if (loungeMusicMode == musicMode && !loungePlaylistActive) return;
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeMusicMode = musicMode;
            loungeInitialSourceRestored = true;
            string epId = Network?.ExternalSources?.ActiveEndpoint?.Id ?? "";
            string saved = Network?.ExternalSources?.GetSavedScopedSelection(LoungeSourceScopeKey(epId, musicMode)) ?? "";
            loungeBiliMode = musicMode && saved == "__bili__";
            loungeComicFavMode = !musicMode && saved == ComicFavoriteRules.SourceOptionId;
            loungeLocalMode = !loungeBiliMode && !loungeComicFavMode && saved == "__local__";
            ResetLoungeChannelsAndFilters();
            State.Search = "";
            State.Invalidate();
            ConfigureBrowserCells();
            Show();
        }

        void SelectLoungeComicFavorites(bool rememberSelection)
        {
            if (!loungeMusicMode && loungeComicFavMode && !loungePlaylistActive) return;
            if (!loungeMusicMode && !loungeComicFavMode)
                loungePrevComicSource = CurrentNonFavComicSourceId();
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeMusicMode = false;
            loungeComicFavMode = true;
            loungeLocalMode = false;
            loungeBiliMode = false;
            loungeInitialSourceRestored = true;
            if (rememberSelection)
                RememberLoungeSourceSelection(ComicFavoriteRules.SourceOptionId);
            State.Search = "";
            State.Invalidate();
            ConfigureBrowserCells();
            Show();
        }

        void ToggleLoungeComicFavoritesShortcut()
        {
            if (loungeMusicMode) return;
            if (!loungeComicFavMode)
            {
                SelectLoungeComicFavorites(rememberSelection: true);
                return;
            }
            string back = loungePrevComicSource;
            if (back == LoungeRules.LocalSourceOptionId)
            {
                RememberLoungeSourceSelection(LoungeRules.LocalSourceOptionId);
                SelectLoungeSource(local: true, bili: false);
            }
            else if (!string.IsNullOrEmpty(back) && back != "__online__" && loungeChannels.Any(c => c.Id == back))
            {
                RememberLoungeSourceSelection(back);
                SelectLoungeChannel(back);
            }
            else if (loungeChannels.Count > 0)
            {
                string fallbackId = loungeChannels[0].Id;
                RememberLoungeSourceSelection(fallbackId);
                SelectLoungeChannel(fallbackId);
            }
            else if (Network.ExternalSources.HasAnyEndpoint)
            {
                SelectLoungeSource(local: false, bili: false);
            }
            else
            {
                RememberLoungeSourceSelection(LoungeRules.LocalSourceOptionId);
                SelectLoungeSource(local: true, bili: false);
            }
        }

        void SelectLoungeSource(bool local, bool bili)
        {
            if (!loungeComicFavMode && loungeLocalMode == local && loungeBiliMode == bili && !loungePlaylistActive) return;
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeComicFavMode = false;
            loungeInitialSourceRestored = true;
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
            if (!loungeComicFavMode && !loungeLocalMode && !loungeBiliMode && !loungePlaylistActive && channelId == loungeChannelId) return;
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeComicFavMode = false;
            loungeInitialSourceRestored = true;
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

        void BuildComicReaderToolbar()
        {
            const float width = BrightnessController.StandardTopBarWidth;
            const float height = PhotoToolbar.BarHeight;
            Presentation.SetHeaderHeight(height, width);
            var bar = UIController.GetInstance()?.TopBar;
            PhotoToolbar.ReaderBackButton(header, Style, bar, "返回", () => CloseComicReader(true));
            var favorite = comicReader.ActiveChapter?.FavoriteTemplate;
            if (!string.IsNullOrEmpty(favorite?.Key))
                PhotoToolbar.ReaderFavorite(header, Style, bar, ComicFavorites.Contains(favorite.Key),
                    () => ToggleReaderComicFavorite(favorite), out _);

            float right = width - PlaybackToolbar.FavoriteRight - 29f;
            void Tool(string label, float w, Action click, bool ghost = true, float font = 16f)
            {
                var button = PillButton(header, label, click, Style, false, ghost, font);
                right -= w;
                Box((RectTransform)button.transform, right, (height - 36f) / 2f, w, 36f);
            }

            var zoom = Rect(header, "ComicZoom");
            Box(zoom, right - 120f, (height - 36f) / 2f, 120f, 36f);
            Surface(zoom, new Color(1f, 1f, 1f, .10f), false, Style.Pill);
            Tool("+", 36f, () => comicReader.Zoom(.12f), font: 23f);
            Tool(Mathf.RoundToInt(comicReader.ReaderScale * 100f) + "%", 48f, () => comicReader.SetScale(1f), font: 15f);
            Tool("-", 36f, () => comicReader.Zoom(-.12f), font: 26f);
            var line = Rect(header, "Divider");
            Box(line, right - 8f, (height - 20f) / 2f, 1.5f, 20f);
            Surface(line, new Color(1f, 1f, 1f, .22f), false);
            right -= 14f;
            Tool("下章", 42f, () => comicReader.AdjacentChapter(1));
            PhotoToolbar.ReaderButton(header, Style, "下一页", right - 21f, PhotoToolbar.NextArrowTexture(), () => comicReader.TurnPage(1));
            PhotoToolbar.ReaderButton(header, Style, "上一页", right - 67f, PhotoToolbar.PrevArrowTexture(), () => comicReader.TurnPage(-1));
            right -= 88f;
            Tool("上章", 42f, () => comicReader.AdjacentChapter(-1));
            right -= 8f;
            Tool(comicReader.CurrentModeText(), 86f, comicReader.CycleReadingMode, ghost: false, font: 15f);

            string pages = $"{comicReader.DisplayPage}/{Math.Max(1, comicReader.TotalPages)}";
            if (!comicReader.WebtoonMode)
            {
                const float depthX = width - PlaybackToolbar.StandardDepthRight;
                var depth = PhotoToolbar.ReaderButton(header, Style, comicReader.StereoLabel, depthX,
                    Resources.Load<Texture2D>("PlaybackIcons"), comicReader.ToggleStereo, atlasSlot: 0);
                right = depthX - 21f;
                if (comicReader.StereoEnabled)
                {
                    depth.GetComponentInChildren<RawImage>(true).color = comicReader.IsStereoReady ? Style.readyFrame : Style.preparingFrame;
                    right -= 8f;
                    Tool(comicReader.StereoSourceLabel, 90f, comicReader.ToggleStereoSource, ghost: false, font: 15f);
                    pages += " · " + comicReader.StereoLabel;
                }
            }

            const float left = 80f;
            right -= 14f;
            PhotoToolbar.ReaderTitle(header, Style, "ComicTitle", left, width - right, out var title);
            title.text = comicReader.ActiveChapter?.Label ?? "漫画";
            var info = PanelText(header, "ComicPageInfo", pages, Style.playerCaptionSize, Style.muted);
            Box(info.rectTransform, left, 44f, right - left, 22f);
        }

        static string LoungeSourceScopeKey(string epId, bool musicMode) =>
            $"{(string.IsNullOrEmpty(epId) ? "default" : epId)}::lounge:{(musicMode ? "music" : "comic")}";

        List<(string id, string label)> BuildOrderedLoungeSourceOptions()
        {
            var onlinePairs = new List<(string id, string label)>(loungeChannels.Count);
            for (int i = 0; i < loungeChannels.Count; i++)
                onlinePairs.Add((loungeChannels[i].Id, loungeChannels[i].DisplayName));
            var raw = LoungeRules.BuildFlatSourceTabs(loungeMusicMode, onlinePairs);

            string epId = Network.ExternalSources.ActiveEndpoint?.Id ?? "";
            string scope = LoungeSourceScopeKey(epId, loungeMusicMode);
            var orderedIds = Network.ExternalSources.OrderScopedIds(scope, raw.Select(o => o.id).ToList());
            var byId = new Dictionary<string, (string id, string label)>(raw.Count, StringComparer.Ordinal);
            for (int i = 0; i < raw.Count; i++)
                if (!byId.ContainsKey(raw[i].id)) byId[raw[i].id] = raw[i];

            var result = new List<(string id, string label)>(orderedIds.Count);
            for (int i = 0; i < orderedIds.Count; i++)
                if (byId.TryGetValue(orderedIds[i], out var item))
                    result.Add(item);
            return result;
        }

        string CurrentActiveLoungeRow2SourceId() =>
            LoungeRules.ResolveActiveFlatSourceId(
                loungeMusicMode,
                !loungeMusicMode && loungeComicFavMode,
                loungeBiliMode,
                loungeLocalMode,
                CurrentLoungeChannel()?.Id ?? "",
                loungeChannels.Count);

        void SelectLoungeRow2Source(string selectedId)
        {
            if (string.IsNullOrEmpty(selectedId)) return;
            RememberLoungeSourceSelection(selectedId);
            if (selectedId == LoungeRules.LocalSourceOptionId || selectedId == LoungeRules.BiliSourceOptionId)
                SelectLoungeSource(
                    local: selectedId == LoungeRules.LocalSourceOptionId,
                    bili: selectedId == LoungeRules.BiliSourceOptionId);
            else
                SelectLoungeChannel(selectedId);
        }

        void ApplyLoungeChannelOrder()
        {
            if (loungeChannels.Count <= 1) return;
            string epId = Network.ExternalSources.ActiveEndpoint?.Id ?? "";
            string scope = LoungeSourceScopeKey(epId, loungeMusicMode);
            var orderedIds = Network.ExternalSources.OrderScopedIds(scope, loungeChannels.Select(c => c.Id).ToList());
            var byId = new Dictionary<string, ExternalChannelTab>(loungeChannels.Count, StringComparer.Ordinal);
            for (int i = 0; i < loungeChannels.Count; i++)
                if (!byId.ContainsKey(loungeChannels[i].Id)) byId[loungeChannels[i].Id] = loungeChannels[i];
            loungeChannels.Clear();
            for (int i = 0; i < orderedIds.Count; i++)
                if (byId.TryGetValue(orderedIds[i], out var tab))
                    loungeChannels.Add(tab);
        }

        void RememberLoungeSourceSelection(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            string epId = Network.ExternalSources.ActiveEndpoint?.Id ?? "";
            Network.ExternalSources.SetSavedScopedSelection(LoungeSourceScopeKey(epId, loungeMusicMode), id);
        }

        void OpenLoungeSourcePicker(float scrollY = 0f)
        {
            var opts = BuildOrderedLoungeSourceOptions();
            if (opts.Count == 0) return;
            var store = Network.ExternalSources;
            string epId = store.ActiveEndpoint?.Id ?? "";
            string scope = LoungeSourceScopeKey(epId, loungeMusicMode);
            bool hasCustomOrder = store.HasSavedScopedOrder(scope);
            string currentId = CurrentActiveLoungeRow2SourceId();

            float panelW = Style.panel.x - 2f * Style.inset;
            const float rowPitch = 62f;
            float contentH = Mathf.Max(1, opts.Count) * rowPitch;
            float footH = (hasCustomOrder || store.Endpoints.Count > 1) ? 74f : 20f;
            float maxH = Mathf.Max(260f, Style.panel.y - 36f);
            float h = Mathf.Min(maxH, 92f + contentH + footH);
            float vpH = Mathf.Max(rowPitch, h - 84f - footH);

            string heading = loungeMusicMode ? "选择与排序音乐源" : "选择与排序漫画源";
            var panel = Popup(heading, h);
            var title = PanelText(panel, "Title", $"{heading}（支持置顶、上移、下移并记住上次选择）", Style.labelSize, Style.ink);
            Box(title.rectTransform, 24f, 14f, panelW - 180f, 48f);

            var vp = Rect(panel, "LoungeSrcViewport");
            Box(vp, 24f, 76f, panelW - 48f, vpH);
            Surface(vp, Color.clear, true);
            vp.gameObject.AddComponent<RectMask2D>().softness = new Vector2Int(0, 8);
            var scroll = vp.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.viewport = vp;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 36f;

            var content = Rect(vp, "LoungeSrcContent");
            content.anchorMin = new Vector2(0f, 1f);
            content.anchorMax = content.pivot = new Vector2(1f, 1f);
            content.sizeDelta = new Vector2(0f, contentH);
            scroll.content = content;

            float rowW = panelW - 48f;
            bool multi = opts.Count > 1;
            float labelW = multi ? Mathf.Max(220f, rowW - 316f) : rowW;

            void MoveSource(string targetId, int targetIdx)
            {
                float currentScroll = scroll && scroll.content ? scroll.content.anchoredPosition.y : 0f;
                var currentIds = opts.Select(o => o.id).ToList();
                if (!store.MoveScopedId(scope, currentIds, targetId, targetIdx, out _)) return;
                ApplyLoungeChannelOrder();
                if (visible && InLounge && header)
                {
                    Clear(header);
                    BuildToolbar();
                }
                OpenLoungeSourcePicker(currentScroll);
            }

            for (int i = 0; i < opts.Count; i++)
            {
                var opt = opts[i];
                bool isCur = opt.id == currentId;
                float y = i * rowPitch;
                string capturedId = opt.id;
                int capturedIdx = i;
                var btn = At(content, opt.label, () =>
                {
                    ClosePopup();
                    SelectLoungeRow2Source(capturedId);
                }, 0f, y, labelW, 52f, isCur);
                var lbl = btn.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.alignment = TextAlignmentOptions.MidlineLeft;
                if (multi)
                {
                    if (i > 0)
                    {
                        At(content, "置顶", () => MoveSource(capturedId, 0), rowW - 304f, y, 92f, 52f).name = "置顶_" + capturedId;
                        At(content, "上移", () => MoveSource(capturedId, capturedIdx - 1), rowW - 200f, y, 92f, 52f).name = "上移_" + capturedId;
                    }
                    if (i + 1 < opts.Count)
                    {
                        At(content, "下移", () => MoveSource(capturedId, capturedIdx + 1), rowW - 96f, y, 92f, 52f).name = "下移_" + capturedId;
                    }
                }
            }

            float maxScroll = Mathf.Max(0f, contentH - vpH);
            content.anchoredPosition = new Vector2(0f, Mathf.Clamp(scrollY, 0f, maxScroll));

            float footX = 24f;
            if (hasCustomOrder)
            {
                At(panel, "恢复默认顺序", () =>
                {
                    store.ClearScopedOrder(scope);
                    ClosePopup();
                    RefreshLounge(forceMetadata: true);
                    Feedback("已恢复默认漫听源顺序");
                }, footX, h - 62f, 196f, 48f);
                footX += 212f;
            }
            if (store.Endpoints.Count > 1)
            {
                At(panel, "切换插件端点…", () => OpenExternalEndpointMenu(), footX, h - 62f, 206f, 48f);
            }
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
            float row3Y = row2Y + height + 14f;
            bool hasFilters = HasRow3LoungeFilters();
            bool showRow3 = LoungeRules.ShouldExpandRow3(
                loungePlaylistActive,
                !loungeMusicMode && loungeComicFavMode,
                loungeBiliMode,
                loungeLocalMode,
                loungeLocalStack.Count,
                State.Search,
                hasFilters);
            Presentation.SetHeaderHeight(Style.localHeader + (showRow3 ? height + 14f : 0f));

            // Row 1 (Level 1): [漫画][音乐] (+ multi-endpoint switcher only when >1 endpoints) ... [机内收藏 / 跨屏登录] + Search.
            At(header, "漫画", () => SelectLoungeCategory(false), left, y, 96f, height, !loungeMusicMode);
            left += 96f + gap;
            At(header, "音乐", () => SelectLoungeCategory(true), left, y, 96f, height, loungeMusicMode);
            left += 96f + gap;

            if (store.Endpoints.Count > 1)
            {
                string epLabel = ep != null ? ep.Name : "切换端点";
                float epW = Mathf.Clamp(epLabel.Length * Style.labelSize * 0.9f + 52f, 124f, 220f);
                var epBtn = At(header, epLabel, OpenExternalEndpointMenu, left, y, epW, height, false);
                if (Style.dropdownChevron) AddDropdownChevron(epBtn, epW);
                left += epW + gap;
            }

            float searchW = Mathf.Min(420f, Style.searchSize.x * 0.78f);
            float searchX = right - searchW;
            search = Input(header, State.Search,
                loungeBiliMode ? "搜索已选收藏夹中的视频"
                : (!loungeMusicMode && loungeComicFavMode) ? "搜索机内收藏漫画"
                : loungeMusicMode ? "搜索音乐、歌手或歌单"
                : "搜索漫画关键词", Style, OnSearchSubmitted);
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

            float r1Right = searchX - gap;
            if (!loungeMusicMode)
            {
                string favShortcutLabel = ComicFavoriteRules.FormatToolbarBadge(ComicFavorites.Count);
                float favShortcutW = Mathf.Clamp(favShortcutLabel.Length * Style.labelSize * 0.92f + 34f, 118f, 174f);
                if (r1Right - favShortcutW >= left)
                {
                    At(header, favShortcutLabel, ToggleLoungeComicFavoritesShortcut, r1Right - favShortcutW, y, favShortcutW, height, loungeComicFavMode);
                    r1Right -= favShortcutW + gap;
                }
            }
            else
            {
                string activePluginId = CurrentLoungePluginId();
                if (!string.IsNullOrEmpty(activePluginId) &&
                    loungePluginAuth.TryGetValue(activePluginId, out var pluginAuth) &&
                    pluginAuth != null && pluginAuth.Supported && (pluginAuth.CanQr || pluginAuth.LoggedIn))
                {
                    string authCaption = pluginAuth.LoggedIn
                        ? LoungeRules.FormatPluginAccountBadge(pluginAuth.Nickname, pluginAuth.Subtitle)
                        : "跨屏登录";
                    float authW = Mathf.Clamp(authCaption.Length * Style.labelSize + 32f, 114f, 198f);
                    if (r1Right - authW >= left)
                    {
                        At(header, authCaption, () =>
                        {
                            if (pluginAuth.LoggedIn) OpenLoungePluginAccountPopup(pluginAuth);
                            else OpenLoungePluginQrPopup(pluginAuth.PluginId, pluginAuth.PluginName);
                        }, r1Right - authW, y, authW, height, pluginAuth.LoggedIn);
                        r1Right -= authW + gap;
                    }
                }
            }

            // Row 2 Right (Level 2 actions): 刷新 / 订阅管理或管理收藏夹 / 进入舞台 / 播放全部.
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
            else if (!(!loungeMusicMode && loungeComicFavMode) && !loungePlaylistActive && ep != null && ep.HasAuthUi)
            {
                At(header, "订阅管理", () =>
                {
                    if (Network.ExternalSources.LaunchLocalAuth(ep, CurrentLoungeMode()?.Id ?? ""))
                    {
                        loungePendingAuthRefresh = true;
                        Feedback("正在打开订阅管理，返回后将自动刷新源列表…");
                    }
                }, r2Right - 114f, row2Y, 114f, height);
                r2Right -= 126f;
            }

            var audioCtrl = LoungeAudioController.Instance;
            if (loungeMusicMode && audioCtrl != null && audioCtrl.HasSong)
            {
                At(header, "进入舞台", () => LoungeMusicStage.EnterOrRecenter(false), r2Right - 118f, row2Y, 118f, height, true);
                r2Right -= 130f;
            }

            // Row 2 Left (Level 2): Drill-in / Search / Favorites banner OR flat horizontal sub-source tabs.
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

            if (!loungeMusicMode && loungeComicFavMode)
            {
                At(header, "← 返回", ToggleLoungeComicFavoritesShortcut, r2Left, row2Y, 108f, height);
                r2Left += 120f;
                var favCaption = PanelText(
                    header,
                    "ComicFavoritesCaption",
                    $"机内收藏  ·  共 {ComicFavorites.Count} 部漫画（保存在头显本机）",
                    Style.labelSize,
                    Style.muted);
                Box(favCaption.rectTransform, r2Left, row2Y, Mathf.Max(140f, r2Right - r2Left), height);
                return;
            }

            if (loungeLocalMode && loungeMusicMode && State.Items.Count > 0)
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

            var row2Sources = BuildOrderedLoungeSourceOptions();
            string activeSourceId = CurrentActiveLoungeRow2SourceId();
            var row2Plan = LoungeRules.PlanFlatSourceRow(
                row2Sources,
                activeSourceId,
                Mathf.Max(0f, r2Right - r2Left),
                Style.labelSize,
                gap);
            for (int i = 0; i < row2Plan.ShownCount; i++)
            {
                var opt = row2Sources[i];
                float w = LoungeRules.MeasureFlatSourceTabWidth(opt.label, Style.labelSize);
                string capturedId = opt.id;
                At(header, opt.label, () => SelectLoungeRow2Source(capturedId), r2Left, row2Y, w, height, capturedId == activeSourceId);
                r2Left += w + gap;
            }

            if (row2Plan.HasActionButton)
            {
                var actionBtn = At(header, row2Plan.ActionLabel, () => OpenLoungeSourcePicker(), r2Left, row2Y, row2Plan.ActionWidth, height, row2Plan.SelectedHidden);
                actionBtn.name = row2Plan.IsOverflow ? "更多漫听源" : "排序漫听源";
                if (row2Plan.IsOverflow && Style.dropdownChevron) AddDropdownChevron(actionBtn, row2Plan.ActionWidth);
                r2Left += row2Plan.ActionWidth + gap;
            }

            if (loungeChannels.Count == 0 && r2Right - r2Left >= 150f)
            {
                bool pending = IsLoungeOnlineMetadataPending();
                string statusHint = LoungeRules.ResolveOnlineStatusHint(ep != null, loungeMusicMode, pending, loungeMetadataFailed);
                if (!string.IsNullOrEmpty(statusHint))
                {
                    var stxt = PanelText(header, pending ? "LoungeLoading" : "LoungeHint", statusHint, Style.smallSize, Style.muted);
                    stxt.textWrappingMode = TextWrappingModes.NoWrap;
                    stxt.overflowMode = SafeEllipsis(stxt.font);
                    Box(stxt.rectTransform, r2Left + 4f, row2Y, r2Right - r2Left - 4f, height);
                }
            }

            // Row 3 (Level 3, expanded on demand): local subfolder breadcrumb OR active source sub-category tags.
            if (!showRow3) return;

            if (loungeLocalMode)
            {
                float r3Left = Style.inset;
                At(header, "← 上一级", () =>
                {
                    var prev = loungeLocalStack.Pop();
                    loungeLocalFolder = prev.folder;
                    loungeLocalName = prev.name;
                    Reload();
                }, r3Left, row3Y, 118f, height);
                r3Left += 130f;
                At(header, "根目录", () =>
                {
                    loungeLocalStack.Clear();
                    loungeLocalFolder = "";
                    loungeLocalName = "";
                    Reload();
                }, r3Left, row3Y, 98f, height);
                r3Left += 110f;
                string locCaption = string.IsNullOrEmpty(loungeLocalName)
                    ? "Quest/" + LoungeFiles.PublicRelativePath
                    : LoungeFiles.PublicRelativePath + " / " + loungeLocalName;
                var pathTxt = PanelText(header, "LoungeLocalPath", locCaption, Style.labelSize, Style.muted);
                pathTxt.textWrappingMode = TextWrappingModes.NoWrap;
                pathTxt.overflowMode = SafeEllipsis(pathTxt.font);
                Box(pathTxt.rectTransform, r3Left, row3Y, Mathf.Max(120f, right - r3Left), height);
                return;
            }

            BuildLoungeFilters(row3Y, height, right);
        }

        void BuildLoungeFilters(float y, float height, float right)
        {
            var validGroups = new List<ExternalFilterGroup>();
            for (int i = 0; i < loungeFilters.Count; i++)
            {
                var g = loungeFilters[i];
                if (g != null && g.Options != null && g.Options.Count > 0)
                    validGroups.Add(g);
            }
            if (validGroups.Count == 0) return;

            var primaryGroup = validGroups[0];
            float secRight = right;
            const int maxInlineSecondary = 3;
            int secCount = Mathf.Min(maxInlineSecondary, validGroups.Count - 1);
            for (int i = secCount; i >= 1; i--)
            {
                var sg = validGroups[i];
                string sel = loungeSelections.TryGetValue(sg.Key, out string v) && sg.Options.Exists(o => o.id == v)
                    ? v : sg.Options[0].id;
                string activeLabel = sg.Options.Find(o => o.id == sel).label ?? sg.Label ?? sg.Key;
                bool isDefault = sel == sg.Options[0].id;
                string btnText = isDefault && !string.IsNullOrEmpty(sg.Label) ? $"{sg.Label}·{activeLabel}" : activeLabel;
                float bw = Mathf.Clamp(btnText.Length * Style.labelSize * 0.9f + 42f, 108f, 176f);
                if (secRight - bw < Style.inset + 320f) break;
                var sgCaptured = sg;
                string selCaptured = sel;
                var filterBtn = At(header, btnText, () => Choose(sgCaptured.Label ?? sgCaptured.Key, sgCaptured.Options.ToArray(), selCaptured,
                    id => SelectLoungeFilter(sgCaptured.Key, id)), secRight - bw, y, bw, height, !isDefault);
                if (Style.dropdownChevron) AddDropdownChevron(filterBtn, bw);
                secRight -= bw + 12f;
            }

            float primaryRight = secRight;
            float x = Style.inset;
            var options = primaryGroup.Options;
            string selected = loungeSelections.TryGetValue(primaryGroup.Key, out string value) &&
                              options.Exists(o => o.id == value)
                ? value : options[0].id;
            bool selectedVisible = false;
            int shown = 0;
            foreach (var option in options)
            {
                float width = Mathf.Clamp(option.label.Length * Style.labelSize + 34f, 88f, 204f);
                bool needMoreReserve = shown + 1 < options.Count;
                if (x + width + (needMoreReserve ? 120f : 0f) > primaryRight) break;
                string optId = option.id;
                At(header, option.label, () => SelectLoungeFilter(primaryGroup.Key, optId),
                    x, y, width, height, selected == optId);
                selectedVisible |= selected == optId;
                x += width + 12f;
                shown++;
            }
            if (shown < options.Count)
            {
                string moreLbl = selectedVisible ? "更多" : (options.Find(o => o.id == selected).label ?? primaryGroup.Label ?? "分类");
                float w = Mathf.Clamp(moreLbl.Length * Style.labelSize + 44f, 102f, Mathf.Max(102f, primaryRight - x));
                if (w >= 72f && x + w <= primaryRight + 4f)
                {
                    var moreBtn = At(header, moreLbl, () => Choose(primaryGroup.Label ?? primaryGroup.Key, options.ToArray(), selected,
                        id => SelectLoungeFilter(primaryGroup.Key, id)), x, y, w, height, !selectedVisible);
                    if (Style.dropdownChevron) AddDropdownChevron(moreBtn, w);
                }
            }
        }

        string LoungeEmptyMessage()
        {
            if (!loungeMusicMode && loungeComicFavMode)
                return string.IsNullOrEmpty(State.Search)
                    ? "暂无收藏漫画，可在漫画章节目录或阅读器顶栏点击「机内收藏」添加"
                    : "机内收藏中没有匹配的漫画";
            if (loungeBiliMode)
                return !Repository.Bilibili.LoggedIn ? "请先在设置里登录 B站" :
                    string.IsNullOrEmpty(State.Search) ? "点「管理收藏夹」，选择要当作歌单的 B站收藏夹" : "已选收藏夹里没有匹配的视频";
            if (loungeLocalMode) return LoungeFiles.LocalGuideText;
            if (!Network.ExternalSources.HasAnyEndpoint) return "尚未安装外部插件（可点上方「本机目录」或前往「网盘」浏览本地漫画/音乐）";
            return loungeMusicMode
                ? "当前音乐源暂无内容，可切换上方其他音乐源或点「订阅管理」检查源状态"
                : "当前漫画源暂无内容，可切换上方其他漫画源或点「订阅管理」检查源状态";
        }

        IEnumerator BrowseLounge(CatalogBrowseState state, string cursor, Action<CatalogPage> done)
        {
            int version = state.Version;
            bool appending = !string.IsNullOrEmpty(cursor);
            bool needToolbarRebuild = false;
            if (!appending)
            {
                loungeDetailVersion++;
                ClearLoungePlaylistDrill(restoreParent: false);
                loungeItemMap.Clear();
                loungeFavItemMap.Clear();
                if (!loungeInitialSourceRestored)
                {
                    loungeInitialSourceRestored = true;
                    string initEpId = Network?.ExternalSources?.ActiveEndpoint?.Id ?? "";
                    string initSaved = Network?.ExternalSources?.GetSavedScopedSelection(LoungeSourceScopeKey(initEpId, loungeMusicMode)) ?? "";
                    if (!loungeMusicMode && initSaved == ComicFavoriteRules.SourceOptionId)
                    {
                        loungeComicFavMode = true;
                        loungeLocalMode = false;
                        needToolbarRebuild = true;
                    }
                    else if (!loungeMusicMode && initSaved == "__local__")
                    {
                        loungeLocalMode = true;
                        loungeComicFavMode = false;
                        needToolbarRebuild = true;
                    }
                    else if (loungeMusicMode && initSaved == "__bili__")
                    {
                        loungeBiliMode = true;
                        loungeLocalMode = false;
                        needToolbarRebuild = true;
                    }
                }
            }

            if (!loungeMusicMode && loungeComicFavMode)
            {
                EnsureLoungeOnlineChannelsSummary();
                var store = Network.ExternalSources;
                var activeEp = store.ActiveEndpoint;
                var allFavs = ComicFavorites.Entries;
                string favQuery = (state.Search ?? "").Trim();
                bool needBindActiveLocal = false;
                for (int i = 0; i < allFavs.Count; i++)
                {
                    var f = allFavs[i];
                    if (f == null || !ComicFavoriteRules.MatchesSearch(f, favQuery)) continue;
                    if (f.Kind == ComicFavoriteKind.Online && activeEp != null &&
                        activeEp.Kind == ExternalEndpointKind.LocalBoundService &&
                        string.Equals(activeEp.Id, f.EndpointId, StringComparison.Ordinal) &&
                        string.IsNullOrEmpty(activeEp.Origin))
                    {
                        needBindActiveLocal = true;
                        break;
                    }
                }
                if (needBindActiveLocal)
                {
                    yield return Network.LoungeExternalClient.EnsureReady((_, _) => { });
                    if (state.Version != version) yield break;
                }

                var favPage = BuildComicFavoritesCatalogPage(favQuery);
                if (needToolbarRebuild && visible && InLounge && header && !popover)
                    RebuildToolbarOrDefer();
                done?.Invoke(favPage);
                yield break;
            }

            if (loungeBiliMode)
            {
                EnsureLoungeOnlineChannelsSummary();
                yield return BrowseBiliMusic(state, version, done);
                yield break;
            }

            // Local device storage mode (Quest/Download/ABPlayer/Lounge).
            if (loungeLocalMode)
            {
                EnsureLoungeOnlineChannelsSummary();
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

            bool forceMeta = loungeForceMetadataRefresh;
            loungeForceMetadataRefresh = false;

            Func<bool> isCancelled = () => state.Version != version;

            if (!loungeModesLoaded)
            {
                loungeMetadataFailed = false;
                List<ExternalModeInfo> modes = null;
                string mErr = "";
                yield return client.FetchModes(forceRefresh: forceMeta, (list, e) => { modes = list; mErr = e; });
                if (state.Version != version) yield break;
                if (!string.IsNullOrEmpty(mErr))
                {
                    loungeMetadataFailed = true;
                    if (visible && InLounge && header && !popover) RebuildToolbarOrDefer();
                    done?.Invoke(new CatalogPage { Message = mErr });
                    yield break;
                }
                loungeModes.Clear();
                if (modes != null) loungeModes.AddRange(modes);
                loungeModesLoaded = true;
                loungeMetadataFailed = false;
                needToolbarRebuild = true;
            }

            var activeMode = CurrentLoungeMode();
            if (activeMode == null)
            {
                loungeMetadataFailed = false;
                if (needToolbarRebuild && visible && InLounge && header && !popover) RebuildToolbarOrDefer();
                done?.Invoke(new CatalogPage
                {
                    Message = loungeMusicMode
                        ? "当前插件未提供音乐模式，可点右上「订阅管理」导入音乐订阅，或切换上方「B站收藏夹 / 本机目录」"
                        : "当前插件未提供漫画模式，可点右上「订阅管理」导入漫画订阅，或切换上方「本机目录」"
                });
                yield break;
            }
            if (!activeMode.Ready)
            {
                loungeMetadataFailed = false;
                if (needToolbarRebuild && visible && InLounge && header && !popover) RebuildToolbarOrDefer();
                done?.Invoke(new CatalogPage
                {
                    Message = activeMode.NeedsLogin
                        ? (loungeMusicMode
                            ? "尚未启用在线音乐源，可点击右上「订阅管理」导入或启用，也可切换上方「B站收藏夹 / 本机目录」"
                            : "尚未启用在线漫画源，可点击右上「订阅管理」导入或启用，也可切换上方「本机目录」")
                        : "来源尚未就绪，请点刷新重试"
                });
                yield break;
            }

            var provider = new Provider(client, activeMode);
            string queryText = (state.Search ?? "").Trim();

            if (!loungeChannelsLoaded && !appending)
            {
                loungeMetadataFailed = false;
                List<ExternalChannelTab> chs = null;
                string cErr = "";
                yield return client.FetchChannels(activeMode.Id, forceRefresh: forceMeta, (list, e) => { chs = list; cErr = e; }, isCancelled: isCancelled);
                if (state.Version != version) yield break;
                if (!string.IsNullOrEmpty(cErr))
                {
                    loungeMetadataFailed = true;
                    if (visible && InLounge && header && !popover) RebuildToolbarOrDefer();
                    done?.Invoke(new CatalogPage { Message = cErr });
                    yield break;
                }
                loungeChannels.Clear();
                if (chs != null) loungeChannels.AddRange(chs);
                ApplyLoungeChannelOrder();
                if (loungeChannels.Count > 0 && !loungeChannels.Any(c => c.Id == loungeChannelId))
                {
                    string epId = Network.ExternalSources.ActiveEndpoint?.Id ?? "";
                    string savedCh = Network.ExternalSources.GetSavedScopedSelection(LoungeSourceScopeKey(epId, loungeMusicMode));
                    loungeChannelId = !string.IsNullOrEmpty(savedCh) && loungeChannels.Any(c => c.Id == savedCh)
                        ? savedCh
                        : loungeChannels[0].Id;
                    loungeFilters.Clear();
                    loungeSelections.Clear();
                }
                loungeChannelsLoaded = true;
                loungeMetadataFailed = false;
                needToolbarRebuild = true;
                EnsureLoungePluginAuthLoaded(CurrentLoungePluginId());
                if (visible && InLounge && header && !popover)
                {
                    // Render Row 2 sub-source tabs immediately before FetchFeed so users can switch
                    // away right away if the default comic/music sub-source is slow or unreachable.
                    RebuildToolbarOrDefer();
                    needToolbarRebuild = false;
                }
            }
            else if (!appending)
            {
                EnsureLoungePluginAuthLoaded(CurrentLoungePluginId());
                if (needToolbarRebuild && visible && InLounge && header && !popover)
                {
                    RebuildToolbarOrDefer();
                    needToolbarRebuild = false;
                }
            }

            CatalogPage rawPage = null;
            List<ExternalFilterGroup> filters = null;
            if (!string.IsNullOrEmpty(queryText))
            {
                yield return client.Search(activeMode.Id, queryText, cursor, p => rawPage = p, isCancelled: isCancelled);
            }
            else
            {
                if (loungeChannels.Count == 0)
                {
                    if (needToolbarRebuild && visible && InLounge && header && !popover) RebuildToolbarOrDefer();
                    done?.Invoke(new CatalogPage());
                    yield break;
                }
                yield return client.FetchFeed(activeMode.Id, loungeChannelId, cursor, loungeSelections,
                    (p, groups) => { rawPage = p; filters = groups; }, isCancelled: isCancelled);
            }
            if (state.Version != version) yield break;
            if (rawPage == null)
            {
                if (needToolbarRebuild && visible && InLounge && header && !popover) RebuildToolbarOrDefer();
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
                    SourceLabel = CurrentLoungeChannel()?.DisplayName ?? activeMode.DisplayName,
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
            if (media == null) return;
            if (!loungeMusicMode && loungeFavItemMap.TryGetValue(media.CanonicalKey, out var favEntry))
            {
                StartCoroutine(OpenComicFavoriteRoutine(favEntry));
                return;
            }
            if (!loungeItemMap.TryGetValue(media.CanonicalKey, out var item)) return;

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

        IEnumerator LoadLoungeDetailRoutine(LoungeItem item, int ver, ComicFavoriteEntry fallbackFavorite = null)
        {
            LoungeDetail detail = null;
            string err = "";
            yield return item.Source.Detail(item, (d, e) => { detail = d; err = e; });
            if (ver != loungeDetailVersion) yield break;
            if (detail == null || detail.Routes.Count == 0)
            {
                if (fallbackFavorite != null)
                {
                    ShowUnavailableComicFavoritePopup(fallbackFavorite, string.IsNullOrEmpty(err) ? "目录加载失败" : err);
                }
                else
                {
                    ClosePopup();
                    Feedback(string.IsNullOrEmpty(err) ? "目录加载失败" : err);
                }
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
            var favCandidate = ResolveWorkFavoriteCandidate(item, detail, fallbackFavorite);
            if (favCandidate != null && ComicFavorites.RefreshMetadataIfSaved(favCandidate))
                SyncLoungeComicFavoritesGridIfActive(redrawGrid: true, rebuildToolbar: false);
            RenderLoungeComicDetailPopup(detail, item.Label, saved, favCandidate);
        }

        static ComicFavoriteEntry ResolveWorkFavoriteCandidate(LoungeItem workItem, LoungeDetail detail, ComicFavoriteEntry fallback)
        {
            if (detail != null && detail.Routes.Count > 0 && detail.Routes[0].items.Count > 0)
            {
                var fromChapter = detail.Routes[0].items[0]?.FavoriteTemplate;
                if (fromChapter != null && !string.IsNullOrEmpty(fromChapter.Key))
                    return fromChapter;
            }
            if (workItem?.FavoriteTemplate != null && !string.IsNullOrEmpty(workItem.FavoriteTemplate.Key))
                return workItem.FavoriteTemplate;
            if (workItem?.Source is Provider p)
            {
                return ComicFavoriteRules.CreateOnlineEntry(
                    p.EndpointId,
                    p.EndpointName,
                    p.EndpointOrigin,
                    p.EndpointMediaOrigin,
                    p.ModeId,
                    !string.IsNullOrWhiteSpace(workItem.SourceLabel) ? workItem.SourceLabel : p.Title,
                    !string.IsNullOrWhiteSpace(detail?.ItemId) ? detail.ItemId : workItem.Id,
                    !string.IsNullOrWhiteSpace(detail?.Title) ? detail.Title : workItem.Label,
                    !string.IsNullOrWhiteSpace(detail?.Author) ? detail.Author : (workItem.Artist ?? ""),
                    !string.IsNullOrWhiteSpace(detail?.CoverUrl) ? detail.CoverUrl : (workItem.Cover?.Url ?? ""),
                    !string.IsNullOrWhiteSpace(detail?.ExtraJson) ? detail.ExtraJson : (workItem.Extra ?? ""));
            }
            if (workItem?.Source is LoungeFiles lf && lf.IsLocalDevice && !string.IsNullOrWhiteSpace(workItem.Id))
            {
                return ComicFavoriteRules.CreateLoungeLocalEntry(
                    workItem.Id,
                    !string.IsNullOrWhiteSpace(detail?.Title) ? detail.Title : workItem.Label,
                    !string.IsNullOrWhiteSpace(detail?.CoverUrl) ? detail.CoverUrl : (workItem.Cover?.Url ?? ""));
            }
            return fallback;
        }

        CatalogPage BuildComicFavoritesCatalogPage(string searchQuery)
        {
            loungeFavItemMap.Clear();
            var store = Network.ExternalSources;
            var allFavs = ComicFavorites.Entries;
            var favPage = new CatalogPage();
            for (int i = 0; i < allFavs.Count; i++)
            {
                var f = allFavs[i];
                if (f == null || !ComicFavoriteRules.MatchesSearch(f, searchQuery)) continue;
                var ep = f.Kind == ComicFavoriteKind.Online ? store.FindById(f.EndpointId) : null;
                string coverUrl = ComicFavoriteRules.RehydrateCover(f, ep?.Origin, ep?.MediaOrigin);
                var media = new CatalogMedia
                {
                    Source = LoungeSourceId,
                    Uri = "lounge:ComicFav:" + f.Key,
                    Title = f.Title,
                    Author = ComicFavoriteRules.FormatCardSubtitle(f),
                    Cover = coverUrl,
                    Layout = "mono",
                    Projection = "flat"
                };
                loungeFavItemMap[media.CanonicalKey] = f;
                favPage.Items.Add(media);
            }
            return favPage;
        }

        void SyncLoungeComicFavoritesGridIfActive(bool redrawGrid, bool rebuildToolbar)
        {
            if (InLounge && !loungeMusicMode && loungeComicFavMode &&
                states.TryGetValue(LoungeSourceId + "/" + LoungeSourceId, out var loungeState))
            {
                var favPage = BuildComicFavoritesCatalogPage((loungeState.Search ?? "").Trim());
                loungeState.Items.Clear();
                loungeState.Items.AddRange(favPage.Items);
                loungeState.Next = "";
                loungeState.Message = "";
                loungeState.Loaded = true;
                loungeState.Loading = false;
                if (redrawGrid && visible && !IsComicReaderOpen && ReferenceEquals(State, loungeState))
                    DrawGrid(false);
            }
            if (rebuildToolbar && visible && InLounge && !loungeMusicMode && !IsComicReaderOpen && header && !IsSearchEditing)
            {
                pendingToolbarRebuild = false;
                Clear(header);
                BuildToolbar();
            }
        }

        void ToggleReaderComicFavorite(ComicFavoriteEntry candidate)
        {
            if (candidate == null || !ComicFavorites.Toggle(candidate, out bool added)) return;
            SyncLoungeComicFavoritesGridIfActive(redrawGrid: false, rebuildToolbar: false);
            if (visible && header && IsComicReaderOpen)
            {
                Clear(header);
                BuildToolbar();
            }
            string msg = added ? $"已加入机内收藏：{candidate.Title}" : $"已移出机内收藏：{candidate.Title}";
            if (comicReader && comicReader.IsOpen) comicReader.ShowHint(msg, 2.0f);
            else Feedback(msg);
        }

        void ShowUnavailableComicFavoritePopup(ComicFavoriteEntry fav, string reason)
        {
            if (fav == null) return;
            var panel = Popup(fav.Title, 224f);
            float innerW = panel.rect.width - 48f;
            var heading = PanelText(panel, "Title", fav.Title, Style.headingSize, Style.ink);
            heading.font = Style.cardTemplate.Title.font;
            Box(heading.rectTransform, 24f, 14f, innerW - 140f, 48f);

            string detailMsg = string.IsNullOrWhiteSpace(reason) ? "当前无法打开该收藏漫画。" : $"无法打开该收藏漫画：{reason}";
            var tip = PanelText(panel, "Reason", detailMsg, Style.labelSize, Style.muted);
            tip.textWrappingMode = TextWrappingModes.Normal;
            Box(tip.rectTransform, 24f, 70f, innerW, 64f);

            At(panel, "重试", () =>
            {
                ClosePopup();
                StartCoroutine(OpenComicFavoriteRoutine(fav));
            }, 24f, 152f, 132f, 48f, true);

            At(panel, "移出机内收藏", () =>
            {
                ComicFavorites.Remove(fav.Key);
                ClosePopup();
                SyncLoungeComicFavoritesGridIfActive(redrawGrid: true, rebuildToolbar: true);
                Feedback($"已移出机内收藏：{fav.Title}");
            }, 170f, 152f, 176f, 48f);
        }

        IEnumerator OpenComicFavoriteRoutine(ComicFavoriteEntry fav)
        {
            if (fav == null) yield break;
            switch (fav.Kind)
            {
                case ComicFavoriteKind.Online:
                {
                    var store = Network.ExternalSources;
                    var ep = store.FindById(fav.EndpointId);
                    if (ep == null)
                    {
                        ShowUnavailableComicFavoritePopup(fav, "未找到对应的外部漫画源插件（可能已卸载或未配置）");
                        yield break;
                    }
                    if (store.ActiveEndpoint != ep)
                        store.SelectEndpoint(ep.Id);

                    var panel = Popup(fav.Title, 140f);
                    int ver = ++loungeDetailVersion;
                    var loading = PanelText(panel, "Loading", $"正在读取「{fav.Title}」章节目录…", Style.labelSize, Style.muted);
                    Box(loading.rectTransform, 24f, 20f, panel.rect.width - 180f, 50f);

                    var client = Network.LoungeExternalClient;
                    List<ExternalModeInfo> modes = null;
                    string mErr = "";
                    yield return client.FetchModes(forceRefresh: false, (list, e) => { modes = list; mErr = e; });
                    if (ver != loungeDetailVersion) yield break;
                    var targetMode = modes?.FirstOrDefault(m => string.Equals(m.Id, fav.ModeId, StringComparison.Ordinal));
                    if (targetMode == null)
                    {
                        yield return client.FetchModes(forceRefresh: true, (list, e) => { modes = list; mErr = e; });
                        if (ver != loungeDetailVersion) yield break;
                        targetMode = modes?.FirstOrDefault(m => string.Equals(m.Id, fav.ModeId, StringComparison.Ordinal));
                    }
                    if (targetMode == null)
                    {
                        ShowUnavailableComicFavoritePopup(fav, string.IsNullOrEmpty(mErr) ? "该漫画源模式已不存在或未启用" : mErr);
                        yield break;
                    }
                    if (!targetMode.Ready)
                    {
                        ShowUnavailableComicFavoritePopup(fav, targetMode.NeedsLogin ? "该漫画源需要先完成登录或订阅授权" : "该漫画源尚未就绪，请稍后重试");
                        yield break;
                    }

                    var provider = new Provider(client, targetMode);
                    var workItem = new LoungeItem
                    {
                        Source = provider,
                        Kind = LoungeKind.Comic,
                        Id = fav.ItemId,
                        Title = fav.Title,
                        Artist = fav.Author,
                        SourceLabel = fav.SourceLabel,
                        Cover = provider.Media(fav.Cover),
                        Extra = fav.ExtraJson,
                        FavoriteTemplate = fav
                    };
                    yield return LoadLoungeDetailRoutine(workItem, ver, fallbackFavorite: fav);
                    yield break;
                }

                case ComicFavoriteKind.LoungeLocal:
                {
                    if (string.IsNullOrWhiteSpace(fav.LocalPath) || !Directory.Exists(fav.LocalPath))
                    {
                        ShowUnavailableComicFavoritePopup(fav, "未找到该本机漫画目录（可能已被移动或删除）");
                        yield break;
                    }
                    var panel = Popup(fav.Title, 140f);
                    int ver = ++loungeDetailVersion;
                    var loading = PanelText(panel, "Loading", $"正在读取「{fav.Title}」章节目录…", Style.labelSize, Style.muted);
                    Box(loading.rectTransform, 24f, 20f, panel.rect.width - 180f, 50f);

                    loungeLocalSource ??= new LoungeFiles(Network);
                    string queryName = string.Equals(fav.Title, loungeLocalSource.Title, StringComparison.Ordinal) ? "" : fav.Title;
                    LoungeListing localList = null;
                    string localErr = "";
                    yield return loungeLocalSource.Browse(new LoungeQuery
                    {
                        Music = false,
                        Folder = fav.LocalPath,
                        Name = queryName
                    }, (l, e) => { localList = l; localErr = e; });
                    if (ver != loungeDetailVersion) yield break;
                    var comicItem = localList?.Items.FirstOrDefault(i => i.Kind == LoungeKind.Comic);
                    if (comicItem == null)
                    {
                        ShowUnavailableComicFavoritePopup(fav, string.IsNullOrEmpty(localErr) ? "该本机目录中暂无可读取的漫画章节或图片" : localErr);
                        yield break;
                    }
                    comicItem.FavoriteTemplate = ComicFavoriteRules.CreateLoungeLocalEntry(
                        comicItem.Id,
                        comicItem.Label,
                        comicItem.Cover?.Url ?? fav.Cover);
                    yield return LoadLoungeDetailRoutine(comicItem, ver, fallbackFavorite: fav);
                    yield break;
                }

                case ComicFavoriteKind.DeviceArchive:
                {
                    if (!string.IsNullOrWhiteSpace(fav.LocalPath))
                    {
                        if (!File.Exists(fav.LocalPath))
                        {
                            ShowUnavailableComicFavoritePopup(fav, "未找到该头显本地漫画包（可能已被移动或删除）");
                            yield break;
                        }
                        string fileName = Path.GetFileName(fav.LocalPath);
                        string folderLabel = !string.IsNullOrWhiteSpace(fav.Author)
                            ? fav.Author
                            : (Path.GetFileName(Path.GetDirectoryName(fav.LocalPath) ?? "") ?? "头显本地");
                        var clicked = new CatalogMedia
                        {
                            Source = DeviceFolderRules.SourceId,
                            Uri = !string.IsNullOrWhiteSpace(fav.DeviceUri) ? fav.DeviceUri : fav.LocalPath,
                            Title = string.IsNullOrWhiteSpace(fileName) ? (fav.Title + ".cbz") : fileName,
                            Author = folderLabel,
                            DeviceFilePath = fav.LocalPath,
                            DeviceContentUri = fav.ContentUri ?? ""
                        };
                        List<CatalogMedia> siblings = null;
                        try
                        {
                            string parentDir = Path.GetDirectoryName(fav.LocalPath);
                            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
                            {
                                siblings = new List<CatalogMedia>();
                                foreach (var fi in new DirectoryInfo(parentDir).EnumerateFiles())
                                {
                                    if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || fi.Name.StartsWith("."))
                                        continue;
                                    if (!LoungeRules.IsArchive(fi.Name)) continue;
                                    if (string.Equals(fi.FullName, fav.LocalPath, StringComparison.OrdinalIgnoreCase))
                                    {
                                        siblings.Add(clicked);
                                        continue;
                                    }
                                    siblings.Add(new CatalogMedia
                                    {
                                        Source = DeviceFolderRules.SourceId,
                                        Uri = fi.FullName,
                                        Title = fi.Name,
                                        Author = folderLabel,
                                        FileBytes = fi.Length,
                                        DeviceFilePath = fi.FullName
                                    });
                                }
                            }
                        }
                        catch (Exception) { siblings = null; }
                        OpenDeviceComicArchive(clicked, siblings);
                        yield break;
                    }
                    string uri = !string.IsNullOrWhiteSpace(fav.ContentUri) ? fav.ContentUri : fav.DeviceUri;
                    if (string.IsNullOrWhiteSpace(uri))
                    {
                        ShowUnavailableComicFavoritePopup(fav, "本地漫画地址无效");
                        yield break;
                    }
                    OpenDeviceComicArchive(new CatalogMedia
                    {
                        Source = DeviceFolderRules.SourceId,
                        Uri = !string.IsNullOrWhiteSpace(fav.DeviceUri) ? fav.DeviceUri : uri,
                        Title = fav.Title + ".cbz",
                        Author = string.IsNullOrWhiteSpace(fav.Author) ? "头显本地" : fav.Author,
                        DeviceContentUri = fav.ContentUri ?? ""
                    }, null);
                    yield break;
                }

                case ComicFavoriteKind.DeviceImageFolder:
                {
                    if (!string.IsNullOrWhiteSpace(fav.LocalPath))
                    {
                        if (!Directory.Exists(fav.LocalPath))
                        {
                            ShowUnavailableComicFavoritePopup(fav, "未找到该头显本地图片目录（可能已被移动或删除）");
                            yield break;
                        }
                        var imgs = new List<CatalogMedia>();
                        try
                        {
                            foreach (var fi in new DirectoryInfo(fav.LocalPath).EnumerateFiles())
                            {
                                if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || fi.Name.StartsWith("."))
                                    continue;
                                if (!LoungeRules.IsPicture(fi.Name)) continue;
                                imgs.Add(new CatalogMedia
                                {
                                    Source = DeviceFolderRules.SourceId,
                                    Uri = fi.FullName,
                                    Title = fi.Name,
                                    Author = fav.Title,
                                    FileBytes = fi.Length,
                                    DeviceFilePath = fi.FullName
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            ShowUnavailableComicFavoritePopup(fav, ex.Message);
                            yield break;
                        }
                        if (imgs.Count == 0)
                        {
                            ShowUnavailableComicFavoritePopup(fav, "该目录中暂无可读取的图片");
                            yield break;
                        }
                        OpenDeviceComicImages(imgs, fav.Title, string.IsNullOrWhiteSpace(fav.FolderKey) ? fav.LocalPath : fav.FolderKey);
                        yield break;
                    }
                    if (fav.PageUris != null && fav.PageUris.Count > 0)
                    {
                        var imgs = new List<CatalogMedia>(fav.PageUris.Count);
                        for (int i = 0; i < fav.PageUris.Count; i++)
                        {
                            string u = fav.PageUris[i];
                            imgs.Add(new CatalogMedia
                            {
                                Source = DeviceFolderRules.SourceId,
                                Uri = u,
                                Title = $"{i + 1:0000}.jpg",
                                Author = fav.Title,
                                DeviceContentUri = DeviceFolderRules.IsContentUri(u) ? u : ""
                            });
                        }
                        OpenDeviceComicImages(imgs, fav.Title, fav.FolderKey);
                        yield break;
                    }
                    ShowUnavailableComicFavoritePopup(fav, "未找到可读取的本地漫画图片");
                    yield break;
                }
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

        void RenderLoungeComicDetailPopup(LoungeDetail detail, string fallbackTitle, (string route, string episode, int page, float ratio)? saved, ComicFavoriteEntry favCandidate = null)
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
                    At(panel, rName, () => { loungeDetailRouteIdx = idx; loungeDetailPage = 0; RenderLoungeComicDetailPopup(detail, fallbackTitle, saved, favCandidate); }, rx, y, rw, 42f, r == loungeDetailRouteIdx);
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
            if (favCandidate != null && !string.IsNullOrEmpty(favCandidate.Key))
            {
                bool isFav = ComicFavorites.Contains(favCandidate.Key);
                At(panel, isFav ? "已机内收藏" : "机内收藏", () =>
                {
                    if (!ComicFavorites.Toggle(favCandidate, out bool added)) return;
                    SyncLoungeComicFavoritesGridIfActive(redrawGrid: true, rebuildToolbar: true);
                    RenderLoungeComicDetailPopup(detail, fallbackTitle, saved, favCandidate);
                    Feedback(added ? $"已加入机内收藏：{favCandidate.Title}" : $"已移出机内收藏：{favCandidate.Title}");
                }, 276f, footY, 148f, 48f, isFav);
            }
            if (totalPages > 1)
            {
                if (loungeDetailPage > 0)
                    At(panel, "上一批", () => { loungeDetailPage--; RenderLoungeComicDetailPopup(detail, fallbackTitle, saved, favCandidate); }, panel.rect.width - 372f, footY, 112f, 48f);
                var pg = PanelText(panel, "ChPage", $"{start + 1}-{start + count} / {total}", Style.smallSize, Style.muted, true);
                Box(pg.rectTransform, panel.rect.width - 256f, footY, 116f, 48f);
                if (loungeDetailPage + 1 < totalPages)
                    At(panel, "下一批", () => { loungeDetailPage++; RenderLoungeComicDetailPopup(detail, fallbackTitle, saved, favCandidate); }, panel.rect.width - 136f, footY, 112f, 48f);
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
                string archiveTitle = Path.GetFileNameWithoutExtension(m.Title ?? "");
                string localPath = !string.IsNullOrWhiteSpace(m.DeviceFilePath)
                    ? m.DeviceFilePath
                    : DeviceFolderRules.ExtractLocalFilePath(m.Uri);
                var ch = new LoungeItem
                {
                    Kind = LoungeKind.Chapter,
                    Source = source,
                    Id = "device:" + (m.Author ?? ""),
                    Route = "device_archive",
                    Episode = m.Uri,
                    Index = i,
                    Title = archiveTitle,
                    File = BuildDeviceLoungeFile(m),
                    FavoriteTemplate = ComicFavoriteRules.CreateDeviceArchiveEntry(
                        localPath,
                        m.DeviceContentUri ?? (DeviceFolderRules.IsContentUri(m.Uri) ? m.Uri : ""),
                        m.Uri ?? "",
                        archiveTitle,
                        m.Author ?? "")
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
            string firstLocalFile = !string.IsNullOrWhiteSpace(sorted[0].DeviceFilePath)
                ? sorted[0].DeviceFilePath
                : DeviceFolderRules.ExtractLocalFilePath(sorted[0].Uri);
            string localFolderPath = "";
            if (!string.IsNullOrWhiteSpace(firstLocalFile))
            {
                try { localFolderPath = Path.GetDirectoryName(firstLocalFile) ?? ""; }
                catch (ArgumentException) { localFolderPath = ""; }
            }
            string firstCover = !string.IsNullOrWhiteSpace(firstLocalFile)
                ? firstLocalFile
                : (!string.IsNullOrWhiteSpace(sorted[0].DeviceContentUri) ? sorted[0].DeviceContentUri : (sorted[0].Uri ?? ""));
            List<string> fallbackUris = null;
            if (string.IsNullOrWhiteSpace(localFolderPath))
            {
                fallbackUris = new List<string>(Math.Min(sorted.Count, ComicFavoriteRules.MaxStoredPageUris));
                for (int i = 0; i < sorted.Count && fallbackUris.Count < ComicFavoriteRules.MaxStoredPageUris; i++)
                {
                    string u = !string.IsNullOrWhiteSpace(sorted[i].DeviceContentUri) ? sorted[i].DeviceContentUri : (sorted[i].Uri ?? "");
                    if (u.Length > 0) fallbackUris.Add(u);
                }
            }
            string cleanFolderTitle = string.IsNullOrWhiteSpace(folderTitle) ? "头显本地" : folderTitle;
            var source = new DeviceDirectLoungeSource(pageFiles);
            var chapter = new LoungeItem
            {
                Kind = LoungeKind.Chapter,
                Source = source,
                Id = "device_images:" + (folderKey ?? "root"),
                Route = "device_images",
                Episode = folderKey ?? "root",
                Index = 0,
                Title = cleanFolderTitle,
                FavoriteTemplate = ComicFavoriteRules.CreateDeviceImageFolderEntry(
                    localFolderPath,
                    folderKey ?? "root",
                    cleanFolderTitle,
                    firstCover,
                    fallbackUris)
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
