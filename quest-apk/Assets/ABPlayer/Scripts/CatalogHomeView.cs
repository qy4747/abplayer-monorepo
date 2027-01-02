using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    [DefaultExecutionOrder(-30)]
    public sealed partial class CatalogHomeView : MonoBehaviour
    {
        [SerializeField] Canvas mainCanvas, railCanvas;
        [SerializeField] CatalogAppearance appearance;
        public CatalogAppearance Style => appearance;
        public NetworkManager Network { get; private set; }
        public MediaCatalogRepository Repository => Network.Catalog;
        public float CellWidth => (Style.panel.x - 2*(Style.gridInset+Style.cellInset) - (Style.columns-1)*Style.gutter) / Style.columns;
        bool IsGroupTab => Source=="local" && (State.Tab=="actresses" || (State.Tab=="collections" && string.IsNullOrEmpty(State.Collection)));
        public bool IsAvmGrid => Source=="local" && !InTasks && !IsGroupTab;
        public bool InPcFolders => Source == AvmFolderBrowser.Tab && !InTasks;
        public bool InUploaderSpace => !InTasks && Source == "bilibili" && State.Tab == "uploader" && State.UploaderMid > 0;
        public long ActiveUploaderMid => InUploaderSpace ? State.UploaderMid : 0L;
        bool InPhotos => InPcFolders && State.Tab == AvmFolderBrowser.Photos;
        bool InPcRecent => InPcFolders && State.Tab == AvmFolderBrowser.Recent;
        bool InDeviceFolders => InPcFolders && State.Tab == DeviceFolderRules.Tab;
        bool UsesAvm => Source == "local" || (Source == AvmFolderBrowser.Tab && State.Tab is AvmFolderBrowser.Tab or AvmFolderBrowser.Photos);
        bool InFolderList => InPcFolders || InCloudDrive;
        public bool HasPopupOpen => popover != null;
        const int CompactCols = 5;
        const int CompactRows = 4;
        const int GridBottomInset = 20;
        const float DouyinWidth = 744f, DouyinFooter = 86f;
        internal bool DouyinLayout { get; private set; }
        internal float PanelWidth => DouyinLayout ? DouyinWidth : Style.panel.x;
        float GridWidth => DouyinLayout ? DouyinWidth : Style.panel.x - 2 * Style.gridInset;
        float GridHeight => Style.panel.y - 24f - (DouyinLayout ? DouyinFooter : 0f);
#if ABPLAYER_PICO
        const string CompactKey = "ABPlayer.Pico.HomeFiveByFive";
        public bool FiveByFive { get; private set; }
        bool CanUseCompactGrid => !InTasks && !DouyinLayout && (Source == "bilibili" ||
            (InExternalSource && !IsExternalPortraitGrid && !IsShortFeed) || (InEmby && !IsEmbyPortraitGrid));
        internal bool CompactGrid => FiveByFive && CanUseCompactGrid;

        internal void SetFiveByFive(bool enabled)
        {
            if (FiveByFive == enabled) return;
            FiveByFive = enabled;
            PlayerPrefs.SetInt(CompactKey, enabled ? 1 : 0);
            PlayerPrefs.Save();
            if (!ready || !CanUseCompactGrid) return;
            // Settings may cover the catalog or replace the search view entirely.
            int anchor = State.Items.Count == 0 ? 0 :
                layout.FirstVisible((visible ? Offset : State.Offset) - GridTopInset, State.Items.Count);
            ConfigureBrowserCells();
            State.Offset = layout.Top(anchor);
            if (visible)
            {
                DrawGrid(true);
                FillCompactGrid();
            }
        }
#else
        bool CanUseCompactGrid => false;
        internal bool CompactGrid => false;
#endif
        float ActiveRowGap => DouyinLayout ? 15f : CompactGrid ? 13f : Style.rowGap;
        internal float ActiveCaptionHeight => CompactGrid ? 55f : Style.captionHeight;
        float ActiveCellHeight => CompactGrid
            ? (GridHeight - GridTopInset - GridBottomInset - (CompactRows - 1) * ActiveRowGap) / CompactRows
            : ActiveCellWidth / ActiveCoverAspect + Style.captionHeight;
        public int ActiveColumns => DouyinLayout ? 2 : IsShortFeed ? ShortColumns : (IsExternalPortraitGrid || IsEmbyPortraitGrid || InLounge || CompactGrid) ? CompactCols : IsAvmGrid ? 4 : Style.columns;
        public float ActiveGutter => DouyinLayout ? 12f : CompactGrid ? 22f : (IsExternalPortraitGrid || IsEmbyPortraitGrid || InLounge) ? 24f : IsAvmGrid ? 30f : Style.gutter;
        // Center the two-column feed in 76% of the viewport. Leave both the caption and
        // the start of the next card visible even when all recommendations are portrait.
        int ActiveCellInset => DouyinLayout ? 24 : IsDoubleColumnFeed
            ? Mathf.Max(Style.cellInset, Mathf.RoundToInt((Style.panel.x - 2 * Style.gridInset) * .12f))
            : CompactGrid ? 16 : Style.cellInset;
        public float ActiveCoverAspect => DouyinLayout ? .68f : IsDoubleColumnFeed ? .82f : IsLoungeMusicGrid ? 1f : IsLoungeComicGrid ? .72f : IsEmbyPortraitGrid ? .67f : IsExternalPortraitGrid ? .72f : IsAvmGrid ? 1.488f : Style.coverAspect;
        public float ActiveCellWidth => (GridWidth - 2*ActiveCellInset - (ActiveColumns-1)*ActiveGutter) / ActiveColumns;
        public float ActiveCoverHeight => ActiveCellHeight - ActiveCaptionHeight;
#if ABPLAYER_PICO && UNITY_EDITOR
        public static void CheckPicoHomeGrid()
        {
            var root = new GameObject("PICO home layout check", typeof(RectTransform), typeof(Canvas));
            try
            {
                root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                SubtitleFont.CheckCatalogFallback();
                var home = root.AddComponent<CatalogHomeView>();
                home.appearance = CatalogAppearance.Active;
                home.Source = "bilibili";
                var card = CatalogCard.Create(root.transform, home);
                foreach (bool compact in new[] { false, true, false })
                {
                    home.FiveByFive = compact;
                    int cols = home.ActiveColumns;
                    float height = home.GridHeight, stride = home.ActiveCellHeight + home.ActiveRowGap;
                    if (cols != (compact ? CompactCols : 3) || home.MinimumPageItems != (compact ? 21 : 6) ||
                        (compact && Mathf.Abs(GridTopInset + CompactRows * stride - home.ActiveRowGap + GridBottomInset - height) > .1f))
                        throw new InvalidOperationException("PICO catalog layout or pagination mismatch");
                    card.VerifyCompactCaptionFit();
                    foreach (int count in new[] { 0, 14, 20, 21, 87, 173 })
                    {
                        int rows = (count + cols - 1) / cols;
                        for (float y = -GridTopInset; y < rows * stride; y += 7.25f)
                        {
                            var (first, end) = OptimizedLoopVerticalScrollRect.CatalogRows(y, height, stride, rows);
                            if (first < 0 || end > rows || end - first > (compact ? 6 : 4) ||
                                (first > 0 && first * stride > y + .01f) ||
                                (end < rows && end * stride < y + height - .01f))
                                throw new InvalidOperationException($"PICO grid hole at {cols} columns, {count} items, offset {y}");
                        }
                    }
                }
                if (CoverTextureCache.ResizeBilibiliThumbnailUrl("https://i0.hdslb.com/bfs/archive/sample.jpg") != "https://i0.hdslb.com/bfs/archive/sample.jpg@960w.jpg" ||
                    CoverTextureCache.ResizeBilibiliThumbnailUrl("https://i0.hdslb.com/bfs/face/avatar.jpg") != "https://i0.hdslb.com/bfs/face/avatar.jpg@160w.jpg")
                    throw new InvalidOperationException("PICO Bilibili thumbnail resize rule mismatch");
                home.CheckDouyin();
                CheckPhotoFavorites();
                Debug.Log("[ABPlayerPICO] Home 3 / 5x4 / 3, CJK captions, cover thumbnail sizing, virtual rows and append thresholds verified");
            }
            finally { DestroyImmediate(root); }
        }
#endif
        public float FramePadding => Mathf.Max(18,Style.halo+6);
        public string Source { get; private set; }
        public CatalogBrowseState State => states[Source + "/" + tabs[Source]];
        public OptimizedLoopVerticalScrollRect Grid { get; private set; }
        public CardHoverHaloOverlay HoverHalo { get; private set; }
        public bool InTasks { get; private set; }
        public RectTransform MainRoot => main;
        public RectTransform ToolbarRoot => header;
        public CatalogPlaybackTransition Presentation { get; private set; }
        public CatalogDetailDrawer Drawer { get; private set; }
        public static CatalogHomeView Instance { get; private set; }
        readonly Dictionary<string,CatalogBrowseState> states = new();
        readonly Dictionary<string,string> tabs = new() { {"bilibili","recommend"},{"local","movies"},{AvmFolderBrowser.Tab,AvmFolderBrowser.Tab},{RemoteMediaRules.CloudDriveSourceId,RemoteMediaRules.CloudDriveSourceId},{RemoteMediaRules.EmbySourceId,RemoteMediaRules.EmbySourceId},{ExternalSourceRules.SourceId,ExternalSourceRules.SourceId},{LoungeSourceId,LoungeSourceId} };
        readonly Material[] frames=new Material[4];
        readonly Material[] avmFrames=new Material[4];
        readonly Material[] taskFrames=new Material[4];
        readonly Material[] drawerFrames=new Material[4];
        Material holdFrameMat, avmBackdropMat, avmBackdropSource;
        RectTransform main, header, body, pool, popover, popoverBackdrop, tasksRoot, toastBox;
        CanvasGroup toastGroup, popoverGroup;
        readonly Tween toastFade = new(), popoverFade = new();
        const int GridTopInset = 15;
        CatalogGridLayout layout;
        TMP_InputField search;
        TMP_Text info, toast;
        TMP_Text homeDate, homeClock, homeBattery;
        Image batteryFill;
        float nextStatusCheck;
        (long minute, int percent, BatteryStatus state) lastHomeStatus;
        Button retryButton, serviceRetry;
        bool avmWasOffline;
        float toastUntil, lastGridScrollY;
        int autoChainCount;
        int lastBiliAuthVersion = -1;
        bool lastBiliLoggedIn;
        long lastBiliMid;
        string uploaderReturnTab = "recommend";
        float uploaderReturnOffset;
        int uploaderResolveVersion;
        RawImage uploaderHeaderAvatar;
        TMP_Text uploaderHeaderTitle;
        IDisposable viewSubscription;
        bool visible, ready, rebuildOnReturn, pendingToolbarRebuild, suppressingGridScrollTrigger, pendingAutoStartShortRandom;
        int pendingSource;
        CatalogRail rail;
        Cells cells;
        public float Offset => Grid && Grid.m_Content ? Grid.m_Content.anchoredPosition.y : 0;
        public IEnumerable<CatalogCard> VisibleCards => Grid.m_Content.GetComponentsInChildren<CatalogCard>(false);

        void Awake()
        {
            Instance=this;
#if ABPLAYER_PICO
            FiveByFive = PlayerPrefs.GetInt(CompactKey, 0) == 1;
#endif
            if (!appearance) appearance=CatalogAppearance.Active;
            Network=PlayerApp.GetNetworkManager();
            if (!appearance || !mainCanvas || !railCanvas || !Network) { enabled=false; Debug.LogError("Catalog scene bindings are missing"); return; }
            _ = Network.Connections;
            _ = Network.Catalog;
            Source=PlayerPrefs.GetString("ABPlayer.Catalog.Source","bilibili");
            if(!tabs.ContainsKey(Source)) Source="bilibili";
            var initVisibleRoutes = Repository.Capabilities.VisibleRailRoutes(Network.ExternalSources.HasAnyEndpoint);
            if (!initVisibleRoutes.Contains(Source))
                Source = CatalogRailRules.ResolveFallbackContentRoute(initVisibleRoutes, Source, Repository.Capabilities.CanBrowsePcFolders);
            if(Source==AvmFolderBrowser.Tab && !Repository.Capabilities.CanBrowsePcFolders)
                tabs[AvmFolderBrowser.Tab]=DeviceFolderRules.Tab;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (!string.IsNullOrEmpty(XrReplay.FixtureOrigin) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN"))) Source="bilibili";
#endif
            EnsureState();
            var canvasRect=(RectTransform)mainCanvas.transform; canvasRect.sizeDelta=Style.panel;
            SizeCatalogHitArea(Style.panel.x);
            main=Rect(mainCanvas.transform,"Catalog"); Stretch(main);
            body=Rect(main,"Main panel");
            Presentation=gameObject.AddComponent<CatalogPlaybackTransition>();
            header=Presentation.Initialize(this,canvasRect);
            pool=Rect(main,"Card pool"); pool.gameObject.SetActive(false);
            BuildGrid(); BuildMaterials();
            info=PanelText(body,"List status","",Style.titleSize,Style.muted,true);
            Stretch(info.rectTransform); info.gameObject.SetActive(false);
            retryButton=PillButton(body,"重试",OnEmptyActionClicked,Style,true,false,Style.labelSize);
            retryButton.name="List retry";
            var retryRect=(RectTransform)retryButton.transform;
            retryRect.anchorMin=retryRect.anchorMax=retryRect.pivot=new Vector2(.5f,.5f);
            retryRect.anchoredPosition=new Vector2(0f,-72f);
            retryRect.sizeDelta=new Vector2(168f,48f);
            retryButton.gameObject.SetActive(false);
            serviceRetry = PillButton(main,"",RetryOfflineService,Style,true,false,Style.labelSize);
            serviceRetry.name = "Retry service";
            Box((RectTransform)serviceRetry.transform, Style.panel.x * .5f - 190, Style.panel.y - 74, 380, 50);
            serviceRetry.gameObject.SetActive(false);
            rail=new CatalogRail(this,railCanvas); rail.Build();
            Drawer=gameObject.AddComponent<CatalogDetailDrawer>(); Drawer.Initialize(this,mainCanvas);
            toastBox=Rect(main,"Feedback"); Box(toastBox,Style.panel.x*.25f,Style.panel.y-90,Style.panel.x*.5f,62);
            toastGroup=toastBox.gameObject.AddComponent<CanvasGroup>();
            toastGroup.blocksRaycasts=false; toastGroup.interactable=false;
            RoundedSurface(toastBox,Style.surface,31f,false); toast=Text(toastBox,"Text","",Style.labelSize,Color.white,true);
            Stretch(toast.rectTransform); toastBox.gameObject.SetActive(false);
            ready=true;
        }
        void Start()
        {
            if(!ready) return;
            lastBiliAuthVersion = Repository.Bilibili.AuthVersion;
            lastBiliLoggedIn = Repository.Bilibili.LoggedIn;
            lastBiliMid = Repository.Bilibili.Mid;
            Network.ServiceConnectionsChanged+=OnServiceConnectionsChanged;
            Network.ExternalSources.Changed+=OnExternalSourcesChanged;
            Network.CloudDrives.Changed+=OnCloudDrivesChanged;
            Network.EmbyServers.Changed+=OnEmbyServersChanged;
#if ABPLAYER_PICO
            Network.SmbServers.Changed+=OnSmbServersChanged;
#endif
            Repository.Changed+=JobsChanged;
            Repository.CapabilitiesChanged+=OnCapabilitiesChanged;
            Repository.Bilibili.AuthChanged+=OnBilibiliAuthChanged;
            viewSubscription=PlayerApp.GetViewModel().CurrentView.Subscribe(OnView);
            var stick=FindFirstObjectByType<ScrollViewJoystickController>(FindObjectsInactive.Include);
            if(stick) stick.DiscoveryScrollView=Grid;
        }
        void OnDestroy()
        {
            CloseSearchSuggestions();
            CloseComicReader(false);
            CleanupLoungeState();
            CloseBrowser(refreshRail: false);
            ClosePhoto(false);
            DisposePhotoResources();
            CleanupExternalPopupState();
            CleanupCloudDrivePopupState();
            CleanupEmbyPopupState();
            CleanupSmbPopupState();
            DisposeDeviceThumbnails();
            DisposeSmbThumbnails();
            viewSubscription?.Dispose();
#if ABPLAYER_PICO
            if(Network){Network.ServiceConnectionsChanged-=OnServiceConnectionsChanged; Network.ExternalSources.Changed-=OnExternalSourcesChanged; Network.CloudDrives.Changed-=OnCloudDrivesChanged; Network.EmbyServers.Changed-=OnEmbyServersChanged; Network.SmbServers.Changed-=OnSmbServersChanged; Repository.Changed-=JobsChanged; Repository.CapabilitiesChanged-=OnCapabilitiesChanged; Repository.Bilibili.AuthChanged-=OnBilibiliAuthChanged;}
#else
            if(Network){Network.ServiceConnectionsChanged-=OnServiceConnectionsChanged; Network.ExternalSources.Changed-=OnExternalSourcesChanged; Network.CloudDrives.Changed-=OnCloudDrivesChanged; Network.EmbyServers.Changed-=OnEmbyServersChanged; Repository.Changed-=JobsChanged; Repository.CapabilitiesChanged-=OnCapabilitiesChanged; Repository.Bilibili.AuthChanged-=OnBilibiliAuthChanged;}
#endif
            foreach(var m in frames) if(m) Destroy(m);
            foreach(var m in avmFrames) if(m) Destroy(m);
            foreach(var m in taskFrames) if(m) Destroy(m);
            foreach(var m in drawerFrames) if(m) Destroy(m);
            if(holdFrameMat) Destroy(holdFrameMat);
            if(avmBackdropMat) Destroy(avmBackdropMat);
            if(HoverHalo) Destroy(HoverHalo.gameObject);
            if(Instance==this) Instance=null;
        }
        int lastGc0Count;
        float lastSpikeLogTime;

        void Update()
        {
            if(!ready) return;
            if (visible)
            {
                if (Time.unscaledTime >= nextStatusCheck && homeClock.isActiveAndEnabled && !BrowserOpen)
                {
                    var now = DateTime.Now;
                    nextStatusCheck = Time.unscaledTime + Math.Min(5, 60 - now.Second);
                    UpdateHomeStatus(now, SystemInfo.batteryLevel, SystemInfo.batteryStatus);
                }
                float frameMs = Time.unscaledDeltaTime * 1000f;
                int gc0 = System.GC.CollectionCount(0);
                int gcDelta = gc0 - lastGc0Count;
                lastGc0Count = gc0;
                if (frameMs > 25f && Time.unscaledTime - lastSpikeLogTime > 0.25f)
                {
                    lastSpikeLogTime = Time.unscaledTime;
                    int prevFrame = Time.frameCount - 1;
                    float winMs = OptimizedLoopVerticalScrollRect.LastFrameUpdateWindowId == prevFrame ? OptimizedLoopVerticalScrollRect.LastFrameUpdateWindowMs : 0f;
                    float covMs = CoverTextureCache.LastFrameCoverUploadId == prevFrame ? CoverTextureCache.LastFrameCoverUploadMs : 0f;
                    int covFb = CoverTextureCache.LastFrameCoverUploadId == prevFrame ? CoverTextureCache.LastFrameCoverFallbackCount : 0;
                    float ovrMs = SharedOVROverlayCanvas.LastFrameOverlayRenderId == prevFrame ? SharedOVROverlayCanvas.LastFrameOverlayRenderMs : 0f;
                    Debug.LogWarning($"[ScrollPerf] spike={frameMs:F1}ms win={winMs:F1}ms cov={covMs:F1}ms(fb={covFb}) ovr={ovrMs:F1}ms gc0={gcDelta} src={Source} items={State?.Items?.Count ?? 0}");
                }
            }
            if (IsPhotoOpen) TickPhoto();
            else rail.Tick();
            if(toastBox.gameObject.activeSelf && Time.unscaledTime>toastUntil) toastBox.gameObject.SetActive(false);
            if(pendingToolbarRebuild && visible && !InTasks && header && !popover && !IsSearchEditing)
            {
                pendingToolbarRebuild=false;
                Clear(header);
                BuildToolbar();
            }
        }
        bool IsSearchEditing
        {
            get
            {
                if (!search) return false;
                if (search.isFocused) return true;
                if (!string.Equals(search.text ?? "", State.Search ?? "", StringComparison.Ordinal)) return true;
                var helper = search.GetComponent<QuestInputFieldKeyboardHelper>();
                if (helper && helper.IsActivationPending) return true;
                var es = UnityEngine.EventSystems.EventSystem.current;
                if (es && es.currentSelectedGameObject)
                {
                    var sel = es.currentSelectedGameObject.transform;
                    if (sel == search.transform || sel.IsChildOf(search.transform)) return true;
                }
                return false;
            }
        }
        void RebuildToolbarOrDefer()
        {
            if (!visible || InTasks || !header) return;
            if (IsSearchEditing)
            {
                pendingToolbarRebuild = true;
                return;
            }
            pendingToolbarRebuild = false;
            Clear(header);
            BuildToolbar();
        }
        void OnApplicationFocus(bool hasFocus)
        {
            if (hasFocus) nextStatusCheck = 0f;
            if (hasFocus && ready) OnFocusReturnedToDeviceFolders();
        }
        void EnsureState()
        {
            string tabKey = tabs[Source];
            string key = Source + "/" + tabKey;
            if (!states.ContainsKey(key))
            {
                bool isUploader = Source == "bilibili" && tabKey.StartsWith("uploader:", StringComparison.Ordinal);
                long upMid = 0L;
                if (isUploader)
                    long.TryParse(tabKey.Substring("uploader:".Length), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out upMid);
                states[key] = new CatalogBrowseState
                {
                    Tab = isUploader ? "uploader" : tabKey,
                    UploaderMid = upMid
                };
            }
        }
        internal void Remember()
        {
            CloseSearchSuggestions();
            CloseComicReader(false);
            ClosePhoto(false);
            if(visible && !InTasks && Grid) State.Offset=Offset;
            if(search)
            {
                if(search.isFocused) search.DeactivateInputField(clearSelection: true);
                var es=UnityEngine.EventSystems.EventSystem.current;
                if(es && !es.alreadySelecting && es.currentSelectedGameObject == search.gameObject) es.SetSelectedGameObject(null);
            }
            rail?.ClearHover();
            HoverHalo?.Clear();
            ClosePopup(); Drawer?.Close();
        }
        void OnView(ViewModel.PlayerView view)
        {
            if (view?.IsFeedStream != true && Drawer && Drawer.CommentsOpen) Drawer.Close();
            bool next=view?.ViewType==ViewModel.PlayerViewType.Search;
            if(!next && visible) Remember();
            visible=next;
            if(visible)
            {
                nextStatusCheck = 0f;
                Network?.ExternalSources?.RefreshLocalProviders(notify: true);
                if(header.childCount==0 || rebuildOnReturn) Show();
                else if(InTasks) RefreshTasks();
                else
                {
                    if(IsCacheTab) UpdateCached();
                    DrawGrid(true, reuseWindow: CanUseCompactGrid && Grid.prefabSource == cells);
                    FillCompactGrid();
                    if(!IsCacheTab && !State.Loaded && !State.Loading) Fetch(false);
                }
                rebuildOnReturn=false;
            }
            rail.Refresh();
            UpdateServiceHint(Repository.Capabilities);
        }
        public void Navigate(string route)
        {
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            if (FieldDebug.PicoFieldTrace.Current != null)
                FieldDebug.FieldDebugRecorder.RecordCustomEvent("catalog_navigation", new { route });
#endif
            if (route == "browser" && BrowserOpen) return;
            if (visible && route == "bilibili" && InUploaderSpace)
            {
                ExitUploaderSpace();
                return;
            }
            if (visible && route == ExternalSourceRules.SourceId && InExternalAuthorSpace)
            {
                BackFromExternalAuthor();
                return;
            }
            pendingAutoStartShortRandom = false;
            if (InLounge && route != LoungeSourceId) loungeDetailVersion++;
            Remember();
            var vm=PlayerApp.GetViewModel();
            if(route=="settings"){ vm.SwitchToSettingsView(); return; }
            var caps = Repository.Capabilities;
            var visibleRoutes = caps.VisibleRailRoutes(Network.ExternalSources.HasAnyEndpoint);
            if (route == "browser" && visibleRoutes.Contains("browser"))
            {
                if (!visible) vm.SwitchToSearchView();
                OpenBrowser();
                return;
            }
            if (!visibleRoutes.Contains(route))
                route = CatalogRailRules.ResolveFallbackContentRoute(visibleRoutes, route, caps.CanBrowsePcFolders);
            if(route==AvmFolderBrowser.Tab && !caps.CanBrowsePcFolders &&
                tabs[AvmFolderBrowser.Tab] is AvmFolderBrowser.Tab or AvmFolderBrowser.Photos)
                tabs[AvmFolderBrowser.Tab]=DeviceFolderRules.Tab;
            InTasks=route=="tasks";
            if(!InTasks)
            {
                Source=tabs.ContainsKey(route) ? route : "bilibili"; EnsureState();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if(string.IsNullOrEmpty(XrReplay.FixtureOrigin) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN")))
                {
#endif
                PlayerPrefs.SetString("ABPlayer.Catalog.Source",Source);
                PlayerPrefs.Save();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                }
#endif
            }
            if(vm.CurrentView.Value?.ViewType!=ViewModel.PlayerViewType.Search) {rebuildOnReturn=true;vm.SwitchToSearchView();}
            else Show();
        }
        public void SelectTab(string tab)
        {
            if (InPcFolders || InExternalSource || InCloudDrive || InEmby || InLounge) return;
            pendingAutoStartShortRandom = false;
            var caps = Repository.Capabilities;
            if (!caps.CanShowTasks && ((Source == "bilibili" && tab == "cache") || (Source == "local" && tab == "converted")))
                tab = Source == "local" ? "movies" : "recommend";
            bool sameTab = !InTasks && tabs[Source] == tab;
            bool sameCollections = Source == "local" && sameTab && tab == "collections" && !string.IsNullOrEmpty(State.Collection);
            Remember();
            tabs[Source]=tab;
            EnsureState();
            if (sameCollections) State.Invalidate(resetCollection: true);
            else if (sameTab && !State.Loading)
            {
                if (Source == "bilibili") Repository.Bilibili.ClearRegionRankCache();
                else if (Source == "local") Facets = null;
                if (State.Tab is "cache" or "converted" && Repository.Capabilities.IsSpatialOnline)
                    StartCoroutine(Repository.Refresh());
                State.Invalidate();
            }
            Show();
        }
        public void RefreshCurrentCatalog()
        {
            if (InTasks || State.Loading) return;
            if (Source == "bilibili")
            {
                Repository.Bilibili.ClearRegionRankCache();
                if (State.Tab == "cache" && Repository.Capabilities.IsSpatialOnline)
                    StartCoroutine(Repository.Refresh());
                if (InUploaderSpace)
                {
                    var upState = State;
                    Reload();
                    StartCoroutine(FetchUploaderCardForState(upState));
                    return;
                }
            }
            else if (Source == "local")
            {
                Facets = null;
                if (State.Tab == "converted" && Repository.Capabilities.IsSpatialOnline)
                    StartCoroutine(Repository.Refresh());
            }
            Reload();
        }
        internal void InvalidateBilibiliStates(bool resetFavFolder = false)
        {
            foreach (var pair in states)
                if (pair.Key.StartsWith("bilibili/", StringComparison.Ordinal))
                    pair.Value.Invalidate(resetFavFolder: resetFavFolder);
            if (!InTasks && Source == "bilibili")
            {
                if (visible) Show();
                else rebuildOnReturn = true;
            }
        }
        internal void InvalidateAccountFavorites()
        {
            InvalidateBiliMusic();
            if (!states.TryGetValue("bilibili/favorite", out var favorites)) return;
            favorites.Invalidate();
            if (!InTasks && Source == "bilibili" && ReferenceEquals(State, favorites))
            {
                if (visible) Show();
                else rebuildOnReturn = true;
            }
        }

        void OnBilibiliAuthChanged()
        {
            if (!ready) return;
            var bili = Repository.Bilibili;
            bool identityChanged = bili.AuthVersion != lastBiliAuthVersion ||
                                   bili.LoggedIn != lastBiliLoggedIn ||
                                   bili.Mid != lastBiliMid;
            lastBiliAuthVersion = bili.AuthVersion;
            lastBiliLoggedIn = bili.LoggedIn;
            lastBiliMid = bili.Mid;
            if (identityChanged)
            {
                LoungeAudioController.Instance?.OnBiliAccountChanged();
                InvalidateBiliMusic();
                if (Drawer && Drawer.CommentsOpen && !Drawer.ExternalCommentsOpen) Drawer.Close();
                InvalidateBilibiliStates(resetFavFolder: true);
            }
        }
        void OnServiceConnectionsChanged(bool avmChanged, bool spatialChanged)
        {
            if (avmChanged || spatialChanged) ClosePhoto(false);
            if (avmChanged)
            {
                reconnectVersion++;
                loadingTags=loadingFacets=false;
                nextTagsRetry=0f;
                foreach (var pair in states)
                    if (pair.Key.StartsWith("local/", StringComparison.Ordinal) ||
                        pair.Value.Tab is AvmFolderBrowser.Tab or AvmFolderBrowser.Photos)
                        pair.Value.Invalidate(resetCollection: true);
                Facets=null; pinnedTags=null;
            }
            ApplyCapabilityFolding(Repository.Capabilities, forceRefreshIfVisible: avmChanged || spatialChanged);
        }
        void OnCapabilitiesChanged(ServiceCapabilitySnapshot caps)
        {
            if (!ready) return;
            bool recovered = avmWasOffline && caps.IsAvmOnline;
            avmWasOffline = caps.AvmStatus == ServiceAvailability.Offline;
            ApplyCapabilityFolding(caps, forceRefreshIfVisible: false);
            UpdateServiceHint(caps);
            if (recovered && visible && !InTasks && UsesAvm && !IsCacheTab &&
                !State.Loaded && !State.Loading && State.Items.Count == 0) Fetch(false);
        }
        bool UsesSpatialList => InTasks || State.Tab is "cache" or "converted";
        void UpdateServiceHint(ServiceCapabilitySnapshot caps)
        {
            if (!serviceRetry) return;
            bool spatial = UsesSpatialList;
            bool show = visible && (spatial ? caps.SpatialStatus == ServiceAvailability.Offline :
                UsesAvm && caps.AvmStatus == ServiceAvailability.Offline);
            if (show)
            {
                serviceRetry.GetComponentInChildren<TMP_Text>(true).text =
                    spatial ? "PC 3D 转换已离线 · 重试" : (InPcFolders ? "电脑连接已离线 · 重试" : "AVM 片匣已离线 · 重试");
            }
            serviceRetry.gameObject.SetActive(show);
            Drawer?.UpdateServiceHint(caps);
        }
        internal void RetryOfflineService()
        {
            bool spatial = UsesSpatialList && Drawer?.IsOpen != true;
            Network.RetryService(spatial);
            Feedback(spatial ? "正在重新连接 PC 3D 转换…" : (InPcFolders ? "正在重新连接电脑…" : "正在重新连接 AVM 片匣…"));
        }
        void ApplyCapabilityFolding(ServiceCapabilitySnapshot caps, bool forceRefreshIfVisible)
        {
            if (caps == null) return;
            bool viewChanged = false;
            var visibleRoutes = caps.VisibleRailRoutes(Network?.ExternalSources?.HasAnyEndpoint == true);
            string fallbackRoute = CatalogRailRules.ResolveFallbackContentRoute(visibleRoutes, Source, caps.CanBrowsePcFolders);
            rail?.Refresh();

            if (BrowserOpen && !visibleRoutes.Contains("browser"))
            {
                CloseBrowser(refreshRail: true);
                viewChanged = true;
            }
            if (InTasks && !caps.CanShowTasks)
            {
                InTasks = false;
                if (!visibleRoutes.Contains(Source))
                    Source = fallbackRoute;
                if (Source == AvmFolderBrowser.Tab && !caps.CanBrowsePcFolders &&
                    tabs[AvmFolderBrowser.Tab] is AvmFolderBrowser.Tab or AvmFolderBrowser.Photos)
                    tabs[AvmFolderBrowser.Tab] = DeviceFolderRules.Tab;
                EnsureState();
                viewChanged = true;
            }
            else if (!InTasks && !visibleRoutes.Contains(Source))
            {
                Drawer?.Close();
                DismissEmbyOverlay();
                DismissCloudDriveOverlay();
                Source = fallbackRoute;
                if (Source == AvmFolderBrowser.Tab && !caps.CanBrowsePcFolders &&
                    tabs[AvmFolderBrowser.Tab] is AvmFolderBrowser.Tab or AvmFolderBrowser.Photos)
                    tabs[AvmFolderBrowser.Tab] = DeviceFolderRules.Tab;
                EnsureState();
                viewChanged = true;
            }
            else if (!InTasks && Source == AvmFolderBrowser.Tab && !caps.CanBrowsePcFolders &&
                tabs[AvmFolderBrowser.Tab] is AvmFolderBrowser.Tab or AvmFolderBrowser.Photos)
            {
                Drawer?.Close();
                tabs[AvmFolderBrowser.Tab] = DeviceFolderRules.Tab;
                EnsureState();
                viewChanged = true;
            }
            bool taskFilterReset = NormalizeTaskSourceFilter(caps);
            bool taskToolbarStale = InTasks && header && header.childCount > 0 &&
                lastTasksShowAvmSource != ShouldShowTaskAvmSource(caps);
            if (InTasks && (taskFilterReset || taskToolbarStale))
                forceRefreshIfVisible = true;
            if (!InTasks && Source == "bilibili" && State.Tab == "cache" && !caps.CanShowTasks)
            {
                tabs["bilibili"] = "recommend";
                EnsureState();
                viewChanged = true;
            }
            else if (!InTasks && Source == "local" && State.Tab == "converted" && !caps.CanShowTasks)
            {
                tabs["local"] = "movies";
                EnsureState();
                viewChanged = true;
            }

            rail?.Refresh();
            bool toolbarStale = (!InTasks && header && header.childCount > 0 && ToolbarNeedsRebuildForCapabilities(caps))
                || taskToolbarStale;
            if (!visible)
            {
                if (viewChanged || forceRefreshIfVisible || toolbarStale)
                    rebuildOnReturn = true;
                return;
            }
            if (viewChanged || forceRefreshIfVisible)
            {
                Show();
                return;
            }
            if (toolbarStale)
                RebuildToolbarOrDefer();
        }
        void BuildHomeStatus(RectTransform scroll, RectTransform viewport)
        {
            const float height = 32f;
            viewport.offsetMax = new Vector2(0, -height);
            var bar = Rect(scroll, "Home status");
            bar.anchorMin = bar.anchorMax = bar.pivot = new Vector2(.5f, 1f);
            bar.sizeDelta = new Vector2(480f, height);
            homeDate = Text(bar, "Date", "", Style.labelSize, Style.muted);
            homeDate.alignment = TextAlignmentOptions.Right;
            Box(homeDate.rectTransform, 0, 0, 182, height);
            homeClock = Text(bar, "Clock", "", 26f, Style.ink, true);
            Box(homeClock.rectTransform, 195, 0, 90, height);

            var battery = Rect(bar, "Headset battery");
            Box(battery, 298, 7, 32, 18);
            RoundedSurface(battery, new Color(1, 1, 1, .28f), 4, false);
            var terminal = Rect(battery, "Terminal");
            Box(terminal, 33, 5, 3, 8);
            RoundedSurface(terminal, Style.muted, 1, false);
            batteryFill = RoundedSurface(Rect(battery, "Level"), Style.ink, 2, false);
            homeBattery = Text(bar, "Battery", "", Style.labelSize, Style.ink);
            homeBattery.alignment = TextAlignmentOptions.Left;
            Box(homeBattery.rectTransform, 342, 0, 138, height);
        }

        void UpdateHomeStatus(DateTime now, float level, BatteryStatus state)
        {
            int percent = level >= 0f && level <= 1f ? Mathf.RoundToInt(level * 100f) : -1;
            // Unity can report Charging even when no battery is detected.
            if (percent < 0) state = BatteryStatus.Unknown;
            var status = (now.Ticks / TimeSpan.TicksPerMinute, percent, state);
            if (status == lastHomeStatus) return;
            lastHomeStatus = status;
            homeDate.text = $"{now.Month}月{now.Day}日  周{"日一二三四五六"[(int)now.DayOfWeek]}";
            homeClock.text = $"{now.Hour:00}:{now.Minute:00}";
            bool charging = state == BatteryStatus.Charging;
            bool low = percent >= 0 && percent <= 20;
            homeBattery.text = (percent < 0 ? "--%" : $"{percent}%") +
                (charging ? "  充电中" : state == BatteryStatus.Full ? "  已充满" : low ? "  低电量" : "");
            homeBattery.color = batteryFill.color = charging || state == BatteryStatus.Full
                ? Style.readyFrame : low ? new Color(1f, .68f, .3f) : Style.ink;
            Box(batteryFill.rectTransform, 2, 2, Mathf.Max(0, percent) * .28f, 14);
        }

        void BuildGrid()
        {
            var scroll=Rect(body,"Video grid"); Grid=scroll.gameObject.AddComponent<OptimizedLoopVerticalScrollRect>();
            var hitSurface=HitPlate(scroll);
            hitSurface.raycastPadding=new Vector4(-Style.gridInset,-12f,-Style.gridInset,-12f);
            Grid.recycleCellsInPlace=true; Grid.reuseSiblingsInPlace=true; Grid.avoidSynchronousCanvasRebuild=true; Grid.m_Horizontal=false;
            Grid.m_MovementType=LoopScrollRectBase.MovementType.Clamped; Grid.m_ScrollSensitivity=40;
            var area=Rect(scroll,"Viewport"); Stretch(area);
            BuildHomeStatus(scroll, area);
            var areaClip=area.gameObject.AddComponent<RectMask2D>(); areaClip.softness=new Vector2Int(0,12);
            var content=Rect(area,"Cards"); content.anchorMin=new Vector2(0,1); content.anchorMax=content.pivot=new Vector2(1,1); content.sizeDelta=Vector2.zero;
            layout=content.gameObject.AddComponent<CatalogGridLayout>(); layout.constraint=GridLayoutGroup.Constraint.FixedColumnCount;
            layout.constraintCount=Style.columns; layout.spacing=new Vector2(Style.gutter,Style.rowGap); layout.cellSize=new Vector2(CellWidth,CellWidth/Style.coverAspect+Style.captionHeight);
            layout.padding=new RectOffset(Style.cellInset,Style.cellInset,GridTopInset,GridBottomInset);
            var fitter=content.gameObject.AddComponent<ContentSizeFitter>(); fitter.verticalFit=ContentSizeFitter.FitMode.PreferredSize;
            Grid.content=content; Grid.viewport=area; cells=new Cells(this); Grid.prefabSource=cells; Grid.dataSource=cells;
            Grid.m_OnValueChanged.AddListener(_ =>
            {
                float curY = Offset;
                float prevY = lastGridScrollY;
                lastGridScrollY = curY;
                if (!suppressingGridScrollTrigger && IsNearScrollBottom(curY, prevY))
                    RequestMoreFromGrid();
            });
            Grid.onScrollPastEnd=()=>{ if(!suppressingGridScrollTrigger) RequestMoreFromGrid(); };
            HoverHalo = CardHoverHaloOverlay.Create(() =>
                visible && main.gameObject.activeInHierarchy && !InTasks && !IsPhotoOpen && !IsComicReaderOpen &&
                !HasPopupOpen && !suggestBar && (Drawer == null || !Drawer.IsOpen));
        }
        sealed class Cells : BaseLoopScrollDataSource
        {
            readonly CatalogHomeView home;
            readonly Dictionary<Transform, CatalogCard> cardCache = new();
            public Cells(CatalogHomeView home) : base(home,null,home.pool) { this.home=home; }
            public override GameObject GetObject(int index) => pool.Count>0 ? base.GetObject(index) : CatalogCard.Create(parentPool,home).gameObject;
            public override void ProvideData(Transform cell,int index)
            {
                if (index >= 0 && index < home.State.Items.Count)
                {
                    if (!cardCache.TryGetValue(cell, out var card) || !card)
                    {
                        card = cell.GetComponent<CatalogCard>();
                        cardCache[cell] = card;
                    }
                    card.Bind(home.State.Items[index],
                        home.layout.CellHeight(index) - home.ActiveCaptionHeight);
                }
            }
        }
        void BuildMaterials()
        {
            if(!Style.frameShader) return;
            FillFrameBuckets(frames,"Catalog frame ",CellWidth,CellWidth/Style.coverAspect,FramePadding,Style.halo,Style.stroke,18f);
            float avmW=(Style.panel.x - 2*(Style.gridInset+Style.cellInset) - 3*30f) / 4f;
            FillFrameBuckets(avmFrames,"Avm frame ",avmW,avmW/1.488f,FramePadding,Style.halo,Style.stroke,18f);
            FillFrameBuckets(taskFrames,"Task frame ",206f,116f,12f,10f,3.5f,12f);
            FillFrameBuckets(drawerFrames,"Drawer frame ",480f,324f,16f,12f,4f,16f);
            holdFrameMat=new Material(Style.frameShader){name="Card hold V2 prism"};
            holdFrameMat.SetFloat("_GlowPadding",FramePadding);
            holdFrameMat.SetFloat("_GlowWidthPixels",Style.halo+2f);
            holdFrameMat.SetFloat("_PanelStrokeWidthPixels",Style.stroke+.5f);
            holdFrameMat.SetFloat("_PanelCornerRadiusPixels",18f);
            holdFrameMat.SetFloat("_Speed",Style.orbitSpeed*1.35f);
            holdFrameMat.SetFloat("_Activity",1f);
            holdFrameMat.SetFloat("_Complete",0f);
            holdFrameMat.SetFloat("_TrackLevel",.26f);
            holdFrameMat.SetFloat("_ArcLevel",1f);
            holdFrameMat.SetFloat("_GlowLevel",1.25f);
            holdFrameMat.SetColor("_ColorBusy",Style.preparingFrame);
        }
        internal Material HoldFrameMaterial(float w,float h,float progress)
        {
            if(!holdFrameMat) return null;
            float pad=FramePadding;
            holdFrameMat.SetVector("_PanelSize",new Vector4(w+2*pad,h+2*pad,0,0));
            holdFrameMat.SetFloat("_Progress",Mathf.Clamp01(progress));
            holdFrameMat.SetFloat("_FillStrength",Mathf.Lerp(0f,.22f,Mathf.Clamp01(progress)));
            return holdFrameMat;
        }
        internal Material AvmBackdropMaterial(Material template)
        {
            if(!template) return null;
            if(avmBackdropMat && avmBackdropSource==template) return avmBackdropMat;
            if(avmBackdropMat) Destroy(avmBackdropMat);
            avmBackdropSource=template;
            avmBackdropMat=new Material(template){name="AVM Card Backdrop Rounded"};
            avmBackdropMat.SetFloat("_Radius",18f);
            avmBackdropMat.SetFloat("_Feather",1.5f);
            avmBackdropMat.SetFloat("_UVRectX",0f);
            avmBackdropMat.SetFloat("_UVRectY",0f);
            avmBackdropMat.SetFloat("_UVRectW",1f);
            avmBackdropMat.SetFloat("_UVRectH",1f);
            avmBackdropMat.SetFloat("_UseUV1Rect",1f);
            return avmBackdropMat;
        }
        void FillFrameBuckets(Material[] target,string prefix,float w,float h,float pad,float halo,float stroke,float corner)
        {
            var colors=new[]{Style.queuedFrame,Style.preparingFrame,Style.readyFrame,Style.failedFrame};
            for(int i=0;i<target.Length;i++){
                var mat=target[i]=new Material(Style.frameShader){name=prefix+i};
                mat.SetVector("_PanelSize",new Vector4(w+2*pad,h+2*pad,0,0));
                mat.SetFloat("_GlowPadding",pad); mat.SetFloat("_GlowWidthPixels",halo);
                mat.SetFloat("_PanelStrokeWidthPixels",stroke); mat.SetFloat("_PanelCornerRadiusPixels",corner);
                mat.SetFloat("_Speed",Style.orbitSpeed); mat.SetFloat("_Activity",i==1 ? 1 : 0); mat.SetFloat("_Complete",i==2 ? 1 : 0);
                mat.SetFloat("_TrackLevel",i==0 ? .14f : i==3 ? .55f : .24f);
                mat.SetColor("_ColorBusy",colors[i]); if(i==2) mat.SetColor("_ColorDone",colors[i]);
            }
        }
        static Material PickFrame(Material[] bucket,SpatialCacheItem cache) => cache?.State switch {
            "queued"=>bucket[0], "buffering" or "ready_partial"=>bucket[1], "ready_full" when cache.Full=>bucket[2], "error"=>bucket[3], _=>null };
        public Material MaterialFor(SpatialCacheItem cache) => PickFrame(IsAvmGrid ? avmFrames : frames,cache);
        internal Material TaskMaterialFor(SpatialCacheItem cache) => PickFrame(taskFrames,cache);
        internal Material DrawerMaterialFor(SpatialCacheItem cache) => PickFrame(drawerFrames,cache);
        void Show()
        {
            string postSubmitSuggest = pendingPostSubmitSuggestQuery;
            pendingPostSubmitSuggestQuery = "";
            CloseSearchSuggestions();
            CloseComicReader(false);
            ClosePhoto(false);
            ClosePopup(); pendingToolbarRebuild=false; Clear(header);
#if ABPLAYER_PICO
            ConfigureDouyinLayout();
#endif
            bool twoRowHeader = !InTasks && (UsesAvm || InPcFolders || InExternalSource || InCloudDrive || InEmby || InLounge || (Source == "bilibili" && State.Tab is "short" or "live"));
            Presentation.SetHeaderHeight(twoRowHeader ? Style.localHeader : Style.onlineHeader);
            Stretch(body);
            Box((RectTransform)Grid.transform,(Style.panel.x-GridWidth)*.5f,12,GridWidth,GridHeight);
            Grid.gameObject.SetActive(!InTasks); toastBox.SetAsLastSibling();
            if (tasksRoot)
            {
                savedTasksOffset = tasksScroll.content.anchoredPosition.y;
                tasksScroll.ClearCells();
                tasksRoot.gameObject.SetActive(false);
                Destroy(tasksRoot.gameObject);
                tasksRoot = null;
                tasksScroll = null;
                taskCells = null;
                capacityBar = null;
            }
            if(InTasks){info.gameObject.SetActive(false); if(retryButton) retryButton.gameObject.SetActive(false); BuildTasks();}
            else{
                ConfigureBrowserCells();
                BuildToolbar();
                if (!string.IsNullOrEmpty(postSubmitSuggest) && Source == "bilibili" &&
                    string.Equals(postSubmitSuggest, State.Search ?? "", StringComparison.OrdinalIgnoreCase))
                    RequestSearchSuggestions(postSubmitSuggest, delaySeconds: 0f);
                if(IsCacheTab) UpdateCached();
                DrawGrid(true);
                FillCompactGrid();
                if(!IsCacheTab && !State.Loaded && !State.Loading) Fetch(false);
            }
            rail.Refresh();
            UpdateServiceHint(Repository.Capabilities);
        }
        bool IsCacheTab => State.Tab=="cache" || State.Tab=="favorites" || State.Tab=="converted" || State.Tab==AvmFolderBrowser.Recent;
        void UpdateCached()
        {
            var state=State;
            if (state.Tab == AvmFolderBrowser.Recent)
            {
                int before = state.Items.Count;
                state.Items.Clear();
                state.Items.AddRange(Repository.CombinedFolderRecentItems(Repository.Capabilities.CanBrowsePcFolders));
                state.Loaded = true;
                state.Message = "";
                if (visible && !InTasks && InPcRecent && !popover && header && header.childCount > 0 && before != state.Items.Count)
                {
                    Clear(header);
                    BuildToolbar();
                }
                return;
            }
            var rows=State.Tab=="favorites" ? Repository.Favorites :
                Repository.Jobs.Where(j=>State.Tab=="converted" ? j.Full : j.Full||j.HasOriginal).Select(j=>j.Media);
            state.Items.Clear();
            state.Items.AddRange(rows.Where(m =>
                ExternalSourceRules.ShouldIncludeInCatalogTab(State.Tab, Source, m.Source) &&
                !m.IsPcLocalSource &&
                AvmClient.Contains(m.Title + " " + m.Author + " " + m.ExternalEndpointName, State.Search))
                .OrderByDescending(m => State.Tab == "favorites" ? m.FavoritedAtUtcMs : 0L)
                .ThenBy(m => m.Title));
            state.Loaded=true;
            state.Message = State.Tab == "favorites" ? ""
                : !string.IsNullOrEmpty(Repository.ConnectionMessage) ? Repository.ConnectionMessage
                : (string.IsNullOrEmpty(Network.spatialOrigin) ? CatalogTransport.Error(-1) : "");
            if (State.Tab == "favorites" && Source == "bilibili")
                EnsureExternalFavoritesCoversReady();
        }
        void JobsChanged()
        {
            if(!ready) return;
            rail.Refresh();
            if(Drawer && Drawer.IsOpen) Drawer.RefreshLiveState();
            if(!visible) return;
            if(InTasks){RefreshTasks(); return;}
            if(InExternalFavorites){SyncExternalFavoritesGridIfActive(redrawGrid: true, rebuildToolbar: true); return;}
            if(IsCacheTab){UpdateCached();DrawGrid(false);}
            else if (!InFolderList)
            {
                if (InExternalSource && header && !popover && !IsSearchEditing)
                {
                    pendingToolbarRebuild = false;
                    Clear(header);
                    BuildToolbar();
                }
                foreach(var card in VisibleCards) card.Refresh();
            }
        }
        void DrawGrid(bool restore, int anchor = -1, bool refreshExisting = true, bool reuseWindow = false)
        {
            if(!visible || InTasks) return;
            bool waterfall = DouyinLayout || IsDoubleColumnFeed;
            restore |= waterfall != layout.Waterfall;
            layout.Arrange(waterfall, State.Items, ActiveCaptionHeight, restore);
            if (anchor >= 0) State.Offset = layout.Top(anchor);
            Grid.totalCount=State.Items.Count;
            suppressingGridScrollTrigger=true;
            try
            {
                if (!restore) Grid.RefreshItemCount(refreshExisting);
                else if (!reuseWindow || !Grid.TryReplaceWindow(State.Offset))
                {
                    Canvas.ForceUpdateCanvases();
                    Grid.RefillCells(0, false, State.Offset);
                }
            }
            finally
            {
                suppressingGridScrollTrigger=false;
                lastGridScrollY = Offset;
            }
            bool empty=State.Items.Count==0;
            bool hasMorePages=!empty ? false : (!State.Loading && string.IsNullOrEmpty(State.Message) && !string.IsNullOrEmpty(State.Next));
            info.rectTransform.SetAsLastSibling(); info.gameObject.SetActive(empty);
            info.text=State.Loading ? "正在载入…" : !string.IsNullOrEmpty(State.Message) ? State.Message :
                InPcRecent ? "暂无文件夹最近播放记录\n在「头显本地」或「视频查看」中播放视频后会自动记录在这里" :
                InDeviceFolders ? deviceBrowser.EmptyMessage() :
                InSmbFolders ? SmbEmptyMessage() :
                InPcFolders ? State.Folders.EmptyMessage :
                InCloudDrive ? CloudDriveEmptyMessage() :
                InEmby ? EmbyEmptyMessage() :
                InLounge ? LoungeEmptyMessage() :
                hasMorePages ? "前几页暂无匹配内容" :
                InExternalSource && string.IsNullOrEmpty(State.Search) ? ExternalEmptyMessage() :
                State.Tab=="favorites" ? "头显本地收藏为空" : State.Tab=="favorite" ? "当前 B站账号收藏夹为空" : State.Tab=="history" ? "暂无观看历史" : State.Tab=="toview" ? "稍后再看为空" : State.Tab=="uploader" ? "该 UP主暂无公开投稿" : IsCacheTab ? "暂无可用缓存" : "没有匹配内容";
            if(retryButton)
            {
                bool needsDevicePerm = empty && !State.Loading && InDeviceFolders && deviceBrowser.PermissionState == 0;
                bool showRetry=empty && !State.Loading && !string.IsNullOrEmpty(State.Message);
                bool showAction=needsDevicePerm || showRetry || hasMorePages;
                retryButton.gameObject.SetActive(showAction);
                if(showAction)
                {
                    var btnLabel=retryButton.GetComponentInChildren<TMP_Text>(true);
                    if(btnLabel) btnLabel.text=needsDevicePerm ? "授权访问头显影音" : hasMorePages ? "继续查找" : "重试";
                    retryButton.transform.SetAsLastSibling();
                }
            }
        }
        void OnEmptyActionClicked()
        {
            if (InDeviceFolders && deviceBrowser.PermissionState == 0)
            {
                RequestDeviceMediaPermission();
                return;
            }
            if (UsesSpatialList && Repository.Capabilities.SpatialStatus == ServiceAvailability.Offline)
            {
                RetryOfflineService();
                return;
            }
            if(!State.Loading && State.Items.Count==0 && string.IsNullOrEmpty(State.Message) && !string.IsNullOrEmpty(State.Next))
            {
                autoChainCount=0;
                Fetch(true);
                return;
            }
            Reload();
        }
        // A 20-item grid also needs a partial fifth row to be scrollable.
        int MinimumPageItems => CompactGrid ? CompactCols * CompactRows + 1 : ActiveColumns * 2;
        void FillCompactGrid()
        {
            if (CompactGrid && !IsCacheTab && State.Loaded && State.Items.Count < MinimumPageItems)
                RequestMoreFromGrid();
        }
        bool IsNearScrollBottom(float curY, float prevY)
        {
            if (!Grid || !Grid.m_Content || !Grid.viewRect) return false;
            float threshold = layout ? Mathf.Clamp((layout.cellSize.y + layout.spacing.y) * 1.5f, 460f, 900f) : 620f;
            return CatalogPaginationRules.ShouldTriggerScrollAppend(
                curY, prevY, Grid.m_Content.rect.height, Grid.viewRect.rect.height, threshold);
        }
        void RequestMoreFromGrid()
        {
            if (suppressingGridScrollTrigger || !visible || InTasks || State.Loading || string.IsNullOrEmpty(State.Next) ||
                Time.unscaledTime < State.NextAppendRetryAt) return;
            autoChainCount = 0;
            Fetch(true);
        }

        internal bool RequestMoreBilibili(CatalogBrowseState state)
        {
            if (InTasks || Source != "bilibili" || state != State || string.IsNullOrEmpty(state.Next)) return false;
            if (state.Loading) return true;
            if (Time.unscaledTime < state.NextAppendRetryAt) return false;
            Fetch(true);
            return true;
        }

        void Fetch(bool append, int skippedPages = 0)
        {
            var state=State; if(state.Loading) return;
            if(!append) autoChainCount=0;
            var source=Source; int version=++state.Version; state.Loading=true;
            string cursor=append ? state.Next : "";
            if (!append || state.Items.Count == 0) DrawGrid(false);
            StartCoroutine(Load());
            IEnumerator Load()
            {
                CatalogPage page=null;
                string category=state.Tab;
                if(source == AvmFolderBrowser.Tab && category == DeviceFolderRules.Tab) yield return BrowseDeviceFolders(state, p => page = p);
                else if(source == AvmFolderBrowser.Tab && category == SmbRules.Tab) yield return BrowseSmbFolders(state, p => page = p);
                else if(source=="local" || source == AvmFolderBrowser.Tab) yield return Repository.Avm.Browse(state,cursor,p=>page=p);
                else if(source == ExternalSourceRules.SourceId) yield return BrowseExternal(state,cursor,p=>page=p);
                else if(source == RemoteMediaRules.CloudDriveSourceId) yield return BrowseCloudDrive(state,cursor,p=>page=p);
                else if(source == RemoteMediaRules.EmbySourceId) yield return BrowseEmby(state,cursor,p=>page=p);
                else if(source == LoungeSourceId) yield return BrowseLounge(state,cursor,p=>page=p);
                else yield return Repository.Bilibili.Browse(state,cursor,p=>page=p);
                if(state.Version!=version) yield break;
                if(page==null) page=new CatalogPage { Message="加载失败，点此重试" };
                state.Loading=false;
                bool failed=!string.IsNullOrEmpty(page.Message);
                if(append && failed)
                {
                    if (state == State && category == "short") pendingAutoStartShortRandom = false;
                    // Preserve already-loaded items and pagination cursor on transient page 2+ errors.
                    state.Loaded=true;
                    state.NextAppendRetryAt=Time.unscaledTime+2.5f;
                    if (source == ExternalSourceRules.SourceId)
                        PlayerApp.GetVideoPlayerManager()?.OnExternalPageAppended(state, 0);
                    if(visible && !InTasks && state==State)
                    {
                        DrawGrid(false, refreshExisting: false);
                        Feedback(page.Message);
                    }
                    yield break;
                }
                state.Loaded=!failed; state.Message=page.Message;
                if(!append) state.Items.Clear();
                var keys=new HashSet<string>(state.Items.Select(m=>m.CanonicalKey));
                int added=0; foreach(var item in page.Items) if(keys.Add(item.CanonicalKey)){state.Items.Add(item); added++;}
                bool externalAppend = append && source == ExternalSourceRules.SourceId;
                bool isShortFeed = source == "bilibili" && category == "short";
                if (append)
                {
                    bool deferEmpty = state.Items.Count < MinimumPageItems && !isShortFeed;
                    int maxSkips = isShortFeed ? 0 : CatalogPaginationRules.MaxSkippedEmptyPages;
                    var resolution = CatalogPaginationRules.ResolveAppend(
                        cursor, page.Next, page.Items.Count, added, skippedPages,
                        keepStalledCursorForRetry: externalAppend,
                        deferEmptyPageToUnderfilledChain: deferEmpty,
                        maxSkippedEmptyPages: maxSkips);
                    state.Next = resolution.NextCursor;
                    if (resolution.Action == CatalogAppendAction.AutoSkipNext &&
                        !InTasks && source == Source && state == State)
                    {
                        Fetch(true, skippedPages + 1);
                        yield break;
                    }
                    if (resolution.Action == CatalogAppendAction.CooldownRetry ||
                        (resolution.Action == CatalogAppendAction.AutoSkipNext && !string.IsNullOrEmpty(state.Next)))
                    {
                        state.NextAppendRetryAt = Time.unscaledTime + CatalogPaginationRules.EmptyPageRetryCooldownSeconds;
                        if (visible && !InTasks && state == State && resolution.ShouldNotifyEmpty)
                            Feedback(source == LoungeSourceId ? "暂未找到新内容，请稍后重试" : "暂未找到新视频，请稍后重试");
                    }
                }
                else
                {
                    state.Next = page.Next;
                }
                if (externalAppend)
                    PlayerApp.GetVideoPlayerManager()?.OnExternalPageAppended(state, added);
                if (append && source == "bilibili")
                    PlayerApp.GetVideoPlayerManager()?.OnBilibiliPageAppended(state, added);
                if(visible && !InTasks && state==State)
                {
                    if(!append && source=="bilibili" && category=="favorite" && Repository.Bilibili.FavoriteFolders.Count>0 && !popover)
                    {
                        bool folderValid = !string.IsNullOrEmpty(state.FavFolderId) &&
                            Repository.Bilibili.FavoriteFolders.Any(f => f.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == state.FavFolderId);
                        if(!folderValid)
                            state.FavFolderId=Repository.Bilibili.FavoriteFolders[0].Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        RebuildToolbarOrDefer();
                    }
                    if (source == "bilibili" && category == "uploader")
                    {
                        UpdateUploaderToolbarHeader();
                    }
                    if (source == AvmFolderBrowser.Tab || source == RemoteMediaRules.CloudDriveSourceId || source == RemoteMediaRules.EmbySourceId)
                    {
                        RebuildToolbarOrDefer();
                    }
                    bool extLayoutChanged = false;
                    bool checkExtLayout = !append || (source == ExternalSourceRules.SourceId && (state.Items.Count - added) < 6);
                    if ((source == ExternalSourceRules.SourceId || source == RemoteMediaRules.EmbySourceId || source == LoungeSourceId) && checkExtLayout && layout)
                    {
                        int expectedCols = ActiveColumns;
                        float expectedW = ActiveCellWidth;
                        float expectedH = ActiveCellHeight;
                        if (layout.constraintCount != expectedCols ||
                            Mathf.Abs(layout.cellSize.x - expectedW) > 0.5f ||
                            Mathf.Abs(layout.cellSize.y - expectedH) > 0.5f)
                        {
                            if (append && Grid) state.Offset = Offset;
                            ConfigureBrowserCells();
                            extLayoutChanged = true;
                        }
                    }
                    bool needRestore = ((InPcFolders || InCloudDrive) && state.Offset > 0) || extLayoutChanged;
                    DrawGrid(needRestore, refreshExisting: !append);
                    if(failed && (state.Items.Count>0 || page.Message!=CatalogTransport.Error(-1)))
                        Feedback(page.Message);
                    if(pendingAutoStartShortRandom && source=="bilibili" && category=="short")
                    {
                        if(!failed && state.Items.Count>0)
                        {
                            StartShortRandomStream(fromAutoContinue: true);
                            yield break;
                        }
                        if (failed || string.IsNullOrEmpty(state.Next) || autoChainCount >= 3)
                            pendingAutoStartShortRandom = false;
                    }
                    // Prevent client-side filter pagination deadlock when fewer than one viewport of matches fit page 1.
                    if(!failed && !string.IsNullOrEmpty(state.Next) && state.Items.Count<MinimumPageItems && autoChainCount<3 &&
                        Time.unscaledTime >= state.NextAppendRetryAt)
                    {
                        autoChainCount++;
                        Fetch(true);
                    }
                }
            }
        }
        public void Reload(){pendingAutoStartShortRandom=false; Drawer?.Close(); State.Invalidate(); Show();}
        internal void RefreshLocalFavorites()
        {
            foreach(var state in states.Where(pair=>pair.Key.StartsWith("local/")).Select(pair=>pair.Value))
                if(state.Selected("flags","favorite")) state.Invalidate();
            if(visible && Source=="local" && !State.Loaded && !State.Loading) Fetch(false);
        }
        public void OpenBilibiliUploader(CatalogMedia media)
        {
            if (media == null || media.Group != null ||
                !string.Equals(media.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
                return;
            CloseSearchSuggestions();
            if (media.AuthorMid > 0)
            {
                OpenBilibiliUploader(media.AuthorMid, BilibiliClient.CleanAuthorDisplayName(media.Author), media.Avatar);
                return;
            }
            if (BilibiliClient.IsPgcUri(media.Uri))
            {
                Feedback("番剧/影视内容无 UP主投稿主页");
                return;
            }
            int resolveVer = ++uploaderResolveVersion;
            if (visible) Feedback("正在获取 UP主信息…");
            StartCoroutine(ResolveAndOpenUploader(media, resolveVer));
        }

        IEnumerator ResolveAndOpenUploader(CatalogMedia media, int resolveVer)
        {
            long mid = 0L;
            string name = "", avatar = "", err = "";
            yield return Repository.Bilibili.ResolveAuthorIdentity(media, (m, n, a, e) => { mid = m; name = n; avatar = a; err = e; });
            if (resolveVer != uploaderResolveVersion) yield break;
            if (mid <= 0)
            {
                Feedback(string.IsNullOrEmpty(err) ? "无法识别该视频的 UP主信息" : err);
                yield break;
            }
            OpenBilibiliUploader(mid, name, avatar);
        }

        public void OpenBilibiliUploader(long mid, string authorName, string avatarUrl)
        {
            if (mid <= 0) return;
            uploaderResolveVersion++;
            pendingAutoStartShortRandom = false;

            if (!InUploaderSpace)
            {
                if (Source == "bilibili" && !InTasks &&
                    tabs.TryGetValue("bilibili", out var curTab) && !string.IsNullOrEmpty(curTab) &&
                    !curTab.StartsWith("uploader:", StringComparison.Ordinal))
                {
                    uploaderReturnTab = curTab;
                    uploaderReturnOffset = visible && Grid ? Offset : (states.TryGetValue("bilibili/" + curTab, out var ps) ? ps.Offset : 0f);
                }
                else if (tabs.TryGetValue("bilibili", out var savedBiliTab) && !string.IsNullOrEmpty(savedBiliTab) &&
                         !savedBiliTab.StartsWith("uploader:", StringComparison.Ordinal))
                {
                    uploaderReturnTab = savedBiliTab;
                    uploaderReturnOffset = states.TryGetValue("bilibili/" + savedBiliTab, out var ps) ? ps.Offset : 0f;
                }
                else
                {
                    uploaderReturnTab = "recommend";
                    uploaderReturnOffset = 0f;
                }
            }

            Remember();
            InTasks = false;
            Source = "bilibili";
            string tabKey = "uploader:" + mid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tabs["bilibili"] = tabKey;
            EnsureState();
            var upState = State;
            upState.Tab = "uploader";
            upState.UploaderMid = mid;
            if (string.IsNullOrEmpty(upState.UploaderOrder))
                upState.UploaderOrder = "pubdate";
            string cleanName = BilibiliClient.CleanAuthorDisplayName(authorName);
            if (!string.IsNullOrEmpty(cleanName) && string.IsNullOrEmpty(upState.UploaderName))
                upState.UploaderName = cleanName;
            if (!string.IsNullOrEmpty(avatarUrl) && string.IsNullOrEmpty(upState.UploaderAvatar))
                upState.UploaderAvatar = avatarUrl;

            var vm = PlayerApp.GetViewModel();
            if (vm != null && vm.CurrentView.Value?.ViewType != ViewModel.PlayerViewType.Search)
            {
                rebuildOnReturn = true;
                if (vm.CurrentView.Value?.IsFeedStream == true)
                {
                    vm.NavigateBack();
                    if (vm.CurrentView.Value?.ViewType != ViewModel.PlayerViewType.Search)
                        vm.SwitchToSearchView();
                }
                else
                {
                    vm.SwitchToSearchView();
                }
            }
            else
            {
                Show();
            }

            StartCoroutine(FetchUploaderCardForState(upState));
        }

        IEnumerator FetchUploaderCardForState(CatalogBrowseState upState)
        {
            if (upState == null || upState.UploaderMid <= 0) yield break;
            long mid = upState.UploaderMid;
            BilibiliUploaderCard card = null;
            yield return Repository.Bilibili.FetchUploaderCard(mid, c => card = c);
            if (card == null || upState.UploaderMid != mid) yield break;

            if (!string.IsNullOrEmpty(card.Name))
                upState.UploaderName = card.Name;
            if (!string.IsNullOrEmpty(card.Avatar))
            {
                upState.UploaderAvatar = card.Avatar;
                for (int i = 0; i < upState.Items.Count; i++)
                {
                    if (upState.Items[i] != null && upState.Items[i].AuthorMid == mid)
                        upState.Items[i].Avatar = card.Avatar;
                }
            }
            if (card.ArchiveCount >= 0)
                upState.UploaderArchiveCount = card.ArchiveCount;

            if (visible && InUploaderSpace && State == upState)
            {
                UpdateUploaderToolbarHeader();
                foreach (var c in VisibleCards)
                    if (c && c.Media != null && c.Media.AuthorMid == mid)
                        Network.BindCover(c.Avatar, upState.UploaderAvatar, Style.cardTemplate.Avatar.texture as Texture2D);
            }
        }

        public void ExitUploaderSpace()
        {
            if (!InUploaderSpace) return;
            uploaderResolveVersion++;
            Remember();
            string targetTab = string.IsNullOrEmpty(uploaderReturnTab) ||
                               uploaderReturnTab.StartsWith("uploader:", StringComparison.Ordinal)
                ? "recommend"
                : uploaderReturnTab;
            tabs["bilibili"] = targetTab;
            EnsureState();
            State.Offset = uploaderReturnOffset;
            Show();
        }

        public void Open(CatalogMedia media)
        {
            CloseSearchSuggestions();
            if (media.Source == AvmFolderBrowser.Photos)
            {
                if (InPhotos && media.PhotoId > 0 && State.Items.Contains(media)) OpenPhoto(media);
                return;
            }
            if (media.Group == DeviceFolderRules.FolderGroup || media.Source == DeviceFolderRules.SourceId)
            {
                OpenDeviceFolderMedia(media);
                return;
            }
            if (media.Group == SmbRules.FolderGroup || media.Source == SmbRules.SourceId)
            {
                OpenSmbMedia(media);
                return;
            }
            if (media.Group == AvmFolderBrowser.Tab)
            {
                if (InPcFolders && State.Folders.Enter(media, Offset)) Reload();
                return;
            }
            if (media.Group == RemoteMediaRules.CloudDriveFolderGroup || media.Source == RemoteMediaRules.CloudDriveSourceId)
            {
                OpenCloudDriveMedia(media);
                return;
            }
            if (media.Source == RemoteMediaRules.EmbySourceId)
            {
                OpenEmbyMedia(media);
                return;
            }
            if(media.Group=="actresses"){SetDetailFilter("actress",media.Value); return;}
            if(media.Group=="collections"){State.Collection=media.Value; Reload(); return;}
            if (media.IsPcFile)
            {
                Play(media, part: media.FileId);
                return;
            }
            if(media.Source==ExternalSourceRules.SourceId){OpenExternalMedia(media); return;}
            if(media.Source==LoungeSourceId){OpenLoungeMedia(media); return;}
            if(media.Source=="local" && media.MovieId>0){Drawer.Open(media); return;}
            Play(media);
        }
        public void StartShortRandomStream() => StartShortRandomStream(fromAutoContinue: false);

        void StartShortRandomStream(bool fromAutoContinue)
        {
            if (Source != "bilibili") Navigate("bilibili");
            if (State.Tab != "short") SelectTab("short");
            if (State.Items.Count > 0)
            {
                var history = Repository.Bilibili.ShortHistory;
                var pick = history.Pick(State.Items);
                bool inCooldown = fromAutoContinue && Time.unscaledTime < State.NextAppendRetryAt;
                if (!history.Seen(pick) || inCooldown || (string.IsNullOrEmpty(State.Next) &&
                    (pendingAutoStartShortRandom || State.Shorts == null)))
                {
                    Play(pick);
                    return;
                }
                if (!State.Loading && string.IsNullOrEmpty(State.Next)) State.Invalidate();
            }
            if (fromAutoContinue && Time.unscaledTime < State.NextAppendRetryAt)
            {
                pendingAutoStartShortRandom = false;
                return;
            }
            pendingAutoStartShortRandom = true;
            Feedback("正在按所选标签准备随机片单…");
            if (!State.Loading) Fetch(!string.IsNullOrEmpty(State.Next));
        }
        public void Play(CatalogMedia media,bool force2D=false,int part=-1,SpatialCacheItem explicitCache=null,bool force3D=false)
        {
            CloseSearchSuggestions();
            pendingAutoStartShortRandom = false;
            var item=explicitCache ?? Repository.Find(media);
            bool shortRandom = !InTasks && Source == "bilibili" && State?.Tab == "short";
            IReadOnlyList<CatalogMedia> playlist = InTasks
                ? VisiblePlayableTaskPlaylist()
                : State?.Items;
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(
                media, item, force2D, part, playlist,
                randomMode: shortRandom,
                randomBrowseState: shortRandom ? State : null, force3D: force3D,
                browseState: !InTasks && Source == "bilibili" && !shortRandom ? State : null);
        }
        public void Queue(CatalogMedia media)
        {
            if (!Repository.Capabilities.CanUseRtx3D)
            {
                Feedback(Repository.Capabilities.IsSpatialOnline ? Repository.Capabilities.ConversionError :
                    string.IsNullOrWhiteSpace(Network.spatialOrigin) ? "未配置 PC 3D 转换，可在设置中开启" : "PC 3D 转换当前离线");
                return;
            }
            Repository.Enqueue(media, Feedback);
        }
        public void Favorite(CatalogMedia media)
        {
            ToggleFavorite(media,Feedback);
        }
        internal void ToggleFavorite(CatalogMedia media,Action<string> done) =>
            Repository.ToggleFavorite(media,message=>{
                if(media!=null && media.Source=="local" && !media.IsPcLocalSource) RefreshLocalFavorites();
                done?.Invoke(message);
            });
        public void Feedback(string message)
        {
            if(!toast || string.IsNullOrEmpty(message)) return;
            if(visible && message==CatalogTransport.CacheFull)
            {
                if(Drawer!=null && Drawer.IsOpen) Drawer.Close();
                var panel=Popup("缓存空间不足",200);
                var prompt=PanelText(panel,"Capacity",message,Style.labelSize,Style.ink);
                Box(prompt.rectTransform,32,18,Style.panel.x-240,66);
                At(panel,"查看任务",()=>{ClosePopup();Navigate("tasks");},32,102,174,60,true);
                return;
            }
            toast.text=message; toastUntil=Time.unscaledTime+3;
            bool wasActive=toastBox.gameObject.activeSelf;
            toastBox.gameObject.SetActive(true); toastBox.SetAsLastSibling();
            if(!wasActive && toastGroup)
            {
                toastGroup.alpha=0f;
                toastFade.PlaySmooth(this, 0.14f, t => { if(toastGroup) toastGroup.alpha=t; });
            }
        }
        public bool CloseTopOverlay()
        {
            if (EnvironmentDockButton.Instance?.ClosePopup() == true) return true;
            if (LoungeMusicDockButton.Instance?.ClosePopup() == true) return true;
            if (IsComicReaderOpen) { CloseComicReader(true); return true; }
            if (photo != null) { ClosePhoto(true); return true; }
            if (suggestBar) { DismissSearchSuggestions(); return true; }
            if (BrowserOpen && browserBack?.Invoke() == true) return true;
            if(popover){ ClosePopup(); return true; }
            if (DismissLoungeOverlay()) return true;
            if (DismissEmbyOverlay()) return true;
            if (DismissCloudDriveOverlay()) return true;
            if (DismissSmbOverlay()) return true;
            if(Drawer!=null && Drawer.DismissStep()) return true;
            if (visible && InDeviceFolders && !deviceBrowser.IsRoot)
            {
                BackDeviceFolder();
                return true;
            }
            if (visible && InPcFolders && State.Folders != null && !State.Folders.IsRoot)
            {
                BackToParentFolder();
                return true;
            }
            if(visible && !InTasks && Source=="local" && State.Tab=="collections" && !string.IsNullOrEmpty(State.Collection))
            {
                State.Collection="";
                Reload();
                return true;
            }
            if (visible && InExternalSource && !string.IsNullOrEmpty(State.Search))
            {
                State.Search = "";
                Reload();
                return true;
            }
            if (visible && InExternalSource && extAuthorChannel.Length > 0)
            {
                BackFromExternalAuthor();
                return true;
            }
            if (visible && InUploaderSpace)
            {
                ExitUploaderSpace();
                return true;
            }
            if(visible && InTasks)
            {
                Navigate(Source);
                return true;
            }
            return false;
        }
        void SizeCatalogHitArea(float width)
        {
            var box = mainCanvas.transform.parent.GetComponentInChildren<BoxCollider>(true);
            if (box) box.size = new Vector3(width * .001f, Style.panel.y * .001f, .00001f);
        }

        public void ClosePopup()
        {
            CloseBrowser();
            CleanupExternalPopupState();
            CleanupCloudDrivePopupState();
            CleanupEmbyPopupState();
            CleanupSmbPopupState();
            CleanupLoungePopupState();
            popoverFade.Stop(this);
            if(popoverBackdrop){ popoverBackdrop.gameObject.SetActive(false); Destroy(popoverBackdrop.gameObject); popoverBackdrop=null; }
            if(!popover)return;
            popover.gameObject.SetActive(false); Destroy(popover.gameObject); popover=null;
            if (DouyinLayout) SizeCatalogHitArea(PanelWidth);
        }
        internal void BlockGrid(bool block)
        {
            var ray=mainCanvas.transform.parent.GetComponent<Oculus.Interaction.RayInteractable>(); if(ray) ray.enabled=!block;
            Grid.enabled=!block;
            Presentation.SetDrawerOpen(block);
        }
    }
}
