using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        const float FolderRowHeight = 86f;
        const string PcFolderViewModePref = "ABPlayer.PcFolders.ViewMode";
        const string CloudDriveViewModePref = "ABPlayer.CloudDrive.ViewMode";
        FolderCells folderCells;
        FolderGridCells folderGridCells;
        bool? pcFolderGridCached;
        bool? cloudDriveGridCached;
        readonly DeviceFolderBrowser deviceBrowser = new();
        bool forceDeviceRescan;
        bool pendingDevicePermissionRefresh;
        const int MaxDeviceThumbCache = 48;
        readonly Dictionary<string, Texture2D> deviceThumbCache = new(StringComparer.Ordinal);
        readonly LinkedList<string> deviceThumbLru = new();
        readonly HashSet<string> deviceThumbInFlight = new(StringComparer.Ordinal);
        readonly Dictionary<RawImage, string> deviceThumbTargets = new();
        CancellationTokenSource deviceThumbCts;

        bool PcFolderGridMode
        {
            get => pcFolderGridCached ??= PlayerPrefs.GetInt(PcFolderViewModePref, 0) == 0;
            set
            {
                if (PcFolderGridMode == value) return;
                pcFolderGridCached = value;
                if (Network?.Connections?.IsPreview != true)
                {
                    PlayerPrefs.SetInt(PcFolderViewModePref, value ? 0 : 1);
                    PlayerPrefs.Save();
                }
            }
        }

        bool CloudDriveGridMode
        {
            get => cloudDriveGridCached ??= PlayerPrefs.GetInt(CloudDriveViewModePref, 0) == 0;
            set
            {
                if (CloudDriveGridMode == value) return;
                cloudDriveGridCached = value;
                if (Network?.Connections?.IsPreview != true)
                {
                    PlayerPrefs.SetInt(CloudDriveViewModePref, value ? 0 : 1);
                    PlayerPrefs.Save();
                }
            }
        }

        bool InFolderGrid => (InPcFolders && !InPhotos && PcFolderGridMode) || (InCloudDrive && CloudDriveGridMode);

        void SetPcFolderGridMode(bool grid)
        {
            if (PcFolderGridMode == grid) return;
            PcFolderGridMode = grid;
            ConfigureBrowserCells();
            DrawGrid(false);
            Clear(header);
            BuildToolbar();
        }

        void SetCloudDriveGridMode(bool grid)
        {
            if (CloudDriveGridMode == grid) return;
            CloudDriveGridMode = grid;
            ConfigureBrowserCells();
            DrawGrid(false);
            Clear(header);
            BuildToolbar();
        }

        // Share the scroll controller and input handling, never the library's
        // card pool. Folder grid uses its own lightweight 16:9 thumbnail tile pool.
        void ConfigureBrowserCells()
        {
            BaseLoopScrollDataSource source = cells;
            if (InPhotos) source = photoCells ??= new PhotoCells(this);
            else if (InFolderGrid) source = folderGridCells ??= new FolderGridCells(this);
            else if (InFolderList) source = folderCells ??= new FolderCells(this);
            if (Grid.prefabSource != source)
            {
                Grid.ClearCells();
                Grid.prefabSource = source;
                Grid.dataSource = source;
            }
            layout.padding.left = layout.padding.right = ActiveCellInset;
            if (InPhotos)
            {
                layout.constraintCount = 4;
                layout.spacing = new Vector2(24, 22);
                layout.cellSize = new Vector2((Style.panel.x - 2 * (Style.gridInset + Style.cellInset) - 72) / 4, 310);
                return;
            }
            if (InFolderGrid)
            {
                layout.constraintCount = 4;
                layout.spacing = new Vector2(24f, 22f);
                float tileW = (Style.panel.x - 2 * (Style.gridInset + Style.cellInset) - 72f) / 4f;
                float thumbH = Mathf.Round(tileW * 9f / 16f);
                layout.cellSize = new Vector2(tileW, thumbH + 84f);
                return;
            }
            layout.constraintCount = InFolderList ? 1 : ActiveColumns;
            layout.spacing = InFolderList ? new Vector2(0f, 9f) : new Vector2(ActiveGutter, ActiveRowGap);
            layout.cellSize = InFolderList
                ? new Vector2(Style.panel.x - 2 * (Style.gridInset + Style.cellInset), FolderRowHeight)
                : new Vector2(ActiveCellWidth, ActiveCellHeight);
#if ABPLAYER_PICO
            if (!InFolderList && !IsAvmGrid)
            {
                // The cached download rims are shared by all cards in this grid.
                float pad = 2 * FramePadding;
                var size = new Vector4(layout.cellSize.x + pad, layout.cellSize.y - ActiveCaptionHeight + pad, 0, 0);
                foreach (var frame in frames)
                    if (frame) frame.SetVector("_PanelSize", size);
            }
#endif
        }

        void BackToParentFolder()
        {
            if (!InPcFolders || State.Folders.IsRoot) return;
            State.Invalidate();
            State.Offset = State.Folders.Up();
            Show();
        }

        void BuildFolderToolbar(float y, float height, float reserve)
        {
            if (photo != null) return;
            bool canPc = Repository.Capabilities.CanBrowsePcFolders;
            float left = Style.inset, right = Style.panel.x - Style.inset - reserve;
            if (canPc)
            {
                At(header, "视频查看", () => SwitchFolderTab(AvmFolderBrowser.Tab), left, y, 124, height, !InPhotos && !InPcRecent && !InDeviceFolders && !InSmbFolders);
                At(header, "图片查看", () => SwitchFolderTab(AvmFolderBrowser.Photos), left + 136, y, 124, height, InPhotos);
                At(header, "头显本地", () => SwitchFolderTab(DeviceFolderRules.Tab), left + 272, y, 124, height, InDeviceFolders);
#if ABPLAYER_PICO
                At(header, "局域网 SMB", () => SwitchFolderTab(SmbRules.Tab), left + 408, y, 138, height, InSmbFolders);
                At(header, "最近播放", () => SwitchFolderTab(AvmFolderBrowser.Recent), left + 558, y, 124, height, InPcRecent);
                left += 696;
#else
                At(header, "最近播放", () => SwitchFolderTab(AvmFolderBrowser.Recent), left + 408, y, 124, height, InPcRecent);
                left += 546;
#endif
            }
            else
            {
                At(header, "头显本地", () => SwitchFolderTab(DeviceFolderRules.Tab), left, y, 132, height, InDeviceFolders);
#if ABPLAYER_PICO
                At(header, "局域网 SMB", () => SwitchFolderTab(SmbRules.Tab), left + 146, y, 148, height, InSmbFolders);
                At(header, "最近播放", () => SwitchFolderTab(AvmFolderBrowser.Recent), left + 308, y, 132, height, InPcRecent);
                left += 454;
#else
                At(header, "最近播放", () => SwitchFolderTab(AvmFolderBrowser.Recent), left + 146, y, 132, height, InPcRecent);
                left += 292;
#endif
            }

            float x = Style.gridInset + Style.cellInset, w = Style.panel.x - x * 2;
            if (InSmbFolders)
            {
                BuildSmbToolbar(left, y, height, right, x, w);
                return;
            }
            if (InPcRecent)
            {
                string recentCaption = canPc ? "文件夹  /  最近播放" : "头显本地  /  最近播放";
                var recentPath = PanelText(header, "Folder path", recentCaption, Style.headingSize, Style.ink);
                recentPath.font = Style.cardTemplate.Title.font;
                Box(recentPath.rectTransform, left, y - 4, right - left - 166, height + 8);
                if (State.Items.Count > 0)
                {
                    At(header, "清空记录", () => Confirm(
                        "清空文件夹最近播放记录？\n仅清理头显本地记录，不影响电脑原文件、机内文件与 AVM 片匣历史。",
                        () =>
                        {
                            Repository.ClearPcFolderRecent();
                            Repository.ClearDeviceFolderRecent();
                            UpdateCached();
                            DrawGrid(false);
                            Clear(header);
                            BuildToolbar();
                            Feedback("已清空文件夹最近播放");
                        }), right - 140, y, 140, height);
                }
                string recentSummary = canPc
                    ? $"共 {State.Items.Count} 条（记录头显本地与 PC 文件夹播放的视频）"
                    : $"共 {State.Items.Count} 条（记录头显本地播放的视频）";
                if (PcFolderGridMode)
                    Column("Name", recentSummary, 0, w - 220);
                else
                {
                    Column("Name", $"名称    ·    {recentSummary}", 100, w - 760);
                    Column("Type", "类型", w - 620, 168);
                    Column("Size", "大小", w - 420, 186);
                }
                At(header, "封面", () => SetPcFolderGridMode(true), x + w - 186, 102, 88, height, PcFolderGridMode);
                At(header, "列表", () => SetPcFolderGridMode(false), x + w - 90, 102, 88, height, !PcFolderGridMode);
                return;
            }

            if (InDeviceFolders)
            {
                if (!deviceBrowser.IsRoot)
                {
                    At(header, "上一级", BackDeviceFolder, left, y, 100, height);
                    left += 110;
                    At(header, "根目录", () =>
                    {
                        deviceBrowser.ResetToRoot();
                        RefreshDeviceFolderView(rescan: false);
                    }, left, y, 100, height);
                    left += 114;
                }

                float rightCursor = right;
                At(header, "刷新", () =>
                {
                    if (!State.Loading) RefreshDeviceFolderView(rescan: true);
                }, rightCursor - 94, y, 94, height);
                rightCursor -= 106;

                if (deviceBrowser.PermissionState < 2)
                {
                    At(header, "授权影音", RequestDeviceMediaPermission, rightCursor - 118, y, 118, height, true);
                    rightCursor -= 130;
                }
                else if (deviceBrowser.PermissionState == 2)
                {
                    At(header, "全部文件", RequestDeviceAllFilesPermission, rightCursor - 118, y, 118, height);
                    rightCursor -= 130;
                }

                var folderImages = deviceBrowser.GetAllCurrentFolderMediaByKind(DeviceMediaKind.Photo);
                if (folderImages.Count > 0)
                {
                    string readLbl = $"漫画阅读({folderImages.Count}页)";
                    float readW = Mathf.Clamp(readLbl.Length * Style.labelSize * 0.85f + 30f, 138f, 196f);
                    At(header, readLbl, () => OpenDeviceComicImages(folderImages, deviceBrowser.Caption, deviceBrowser.CurrentRelativePath),
                        rightCursor - readW, y, readW, height, true);
                    rightCursor -= readW + 12f;
                }

                if (deviceBrowser.HasNext)
                {
                    At(header, "下一页", () => { if (!State.Loading && deviceBrowser.ChangePage(1)) RefreshDeviceFolderView(rescan: false); },
                        rightCursor - 104, y, 104, height);
                    rightCursor -= 114;
                }
                if (State.Loaded && (deviceBrowser.HasPrevious || deviceBrowser.HasNext))
                {
                    var pg = PanelText(header, "DevicePage", $"{deviceBrowser.PageNumber} / {deviceBrowser.PageCount}", Style.labelSize, Style.muted, true);
                    Box(pg.rectTransform, rightCursor - 96, y, 96, height);
                    rightCursor -= 102;
                }
                if (deviceBrowser.HasPrevious)
                {
                    At(header, "上一页", () => { if (!State.Loading && deviceBrowser.ChangePage(-1)) RefreshDeviceFolderView(rescan: false); },
                        rightCursor - 104, y, 104, height);
                    rightCursor -= 114;
                }

                var devPath = PanelText(header, "Folder path", deviceBrowser.Caption, Style.headingSize, Style.ink);
                devPath.font = Style.cardTemplate.Title.font;
                devPath.textWrappingMode = TextWrappingModes.NoWrap;
                devPath.overflowMode = SafeEllipsis(devPath.font);
                Box(devPath.rectTransform, left, y - 4, Mathf.Max(120f, rightCursor - left - 12f), height + 8);

                string devSummary = State.Loaded
                    ? $"共 {deviceBrowser.Total} 项{(deviceBrowser.Truncated ? "（已达上限）" : "")}    ·    视频 / 图片 / 音乐 / 漫画"
                    : "头显本地影音";
                if (PcFolderGridMode)
                    Column("Name", devSummary, 0, w - 380);
                else
                {
                    Column("Name", $"名称    ·    {devSummary}", 100, w - 920);
                    Column("Type", "类型", w - 620, 168);
                    Column("Size", "大小 / 内容", w - 420, 186);
                }
                At(header, "图片收藏", () => OpenPhotoFavorites(null), x + w - (PcFolderGridMode ? 352 : 784), 102, 142, height);
                At(header, "封面", () => SetPcFolderGridMode(true), x + w - 186, 102, 88, height, PcFolderGridMode);
                At(header, "列表", () => SetPcFolderGridMode(false), x + w - 90, 102, 88, height, !PcFolderGridMode);
                return;
            }

            var folders = State.Folders ??= new AvmFolderBrowser(InPhotos);
            if (!folders.IsRoot)
            {
                At(header, "上一级", BackToParentFolder, left, y, 112, height);
                left += 126;
                At(header, "根目录", () => { State.Invalidate(resetCollection: true); Show(); }, left, y, 112, height);
                left += 132;
            }
            var path = PanelText(header, "Folder path", folders.Caption, Style.headingSize, Style.ink);
            path.font = Style.cardTemplate.Title.font;
            path.textWrappingMode = TextWrappingModes.NoWrap;
            path.overflowMode = SafeEllipsis(path.font);
            Box(path.rectTransform, left, y - 4, Mathf.Max(120f, right - left - 534), height + 8);
            At(header, "刷新", () => { if (!State.Loading) Reload(); }, right - 105, y, 105, height);
            if (folders.HasPrevious)
                At(header, "上一页", () => ChangePage(-1), right - 518, y, 116, height);
            if (State.Loaded && folders.HasNext)
                At(header, "下一页", () => ChangePage(1), right - 246, y, 116, height);
            var pages = PanelText(header, "Page", State.Loaded ? $"{folders.PageNumber} / {folders.PageCount}" : "",
                Style.labelSize, Style.muted, true);
            Box(pages.rectTransform, right - 402, y, 156, height);

            string count = State.Loaded ? $"名称    ·    共 {folders.Total} 项" : "名称";
            if (State.Loaded && folders.Scanning) count += "    ·    正在扫描，稍后刷新";
            if (InPhotos)
            {
                Column("Photos", State.Loaded ? $"共 {folders.Total} 项    ·    打开图片后可切换电脑 3D / 端侧 3D" : "图片查看", 0, w - 160);
                if (!string.IsNullOrEmpty(folders.LibraryId))
                    At(header, "图片收藏", () => OpenPhotoFavorites(folders.LibraryId), x + w - 142, 102, 142, height);
            }
            else
            {
                if (PcFolderGridMode)
                    Column("Name", State.Loaded ? $"共 {folders.Total} 项{(folders.Scanning ? "    ·    正在扫描，稍后刷新" : "")}" : "视频查看", 0, w - 220);
                else
                {
                    Column("Name", count, 100, w - 760);
                    Column("Type", "类型", w - 620, 168);
                    Column("Size", "大小", w - 420, 186);
                }
                At(header, "封面", () => SetPcFolderGridMode(true), x + w - 186, 102, 88, height, PcFolderGridMode);
                At(header, "列表", () => SetPcFolderGridMode(false), x + w - 90, 102, 88, height, !PcFolderGridMode);
            }

            void SwitchFolderTab(string tab)
            {
                if (!InPcFolders || tab == State.Tab) return;
                Remember();
                tabs[Source] = tab;
                EnsureState();
                Show();
            }

            void Column(string id, string text, float position, float width)
            {
                var label = PanelText(header, id, text, Style.labelSize, Style.muted);
                Box(label.rectTransform, x + position, 102, width, height);
            }
            void ChangePage(int direction)
            {
                if (InPcFolders && !State.Loading && folders.ChangePage(direction)) Reload();
            }
        }

        void RefreshDeviceFolderView(bool rescan)
        {
            if (rescan) forceDeviceRescan = true;
            State.Invalidate();
            Show();
        }

        void BackDeviceFolder()
        {
            if (!InDeviceFolders || deviceBrowser.IsRoot) return;
            State.Invalidate();
            State.Offset = deviceBrowser.Up();
            Show();
        }

        void RequestDeviceMediaPermission()
        {
            pendingDevicePermissionRefresh = true;
            if (DeviceFolderScanner.RequestMediaPermissions())
                Feedback("请在系统弹窗中允许访问影音文件");
            else
                RefreshDeviceFolderView(rescan: true);
        }

        void RequestDeviceAllFilesPermission()
        {
            pendingDevicePermissionRefresh = true;
            if (DeviceFolderScanner.OpenAllFilesAccessSettings())
                Feedback("开启「所有文件访问」后可额外扫描公共目录中的漫画包与外挂字幕");
            else
                Feedback("当前系统不支持跳转全部文件权限设置");
        }

        void OnFocusReturnedToDeviceFolders()
        {
            if (!pendingDevicePermissionRefresh) return;
            pendingDevicePermissionRefresh = false;
            if (visible && InDeviceFolders && !State.Loading)
                RefreshDeviceFolderView(rescan: true);
            else
                forceDeviceRescan = true;
        }

        IEnumerator BrowseDeviceFolders(CatalogBrowseState state, Action<CatalogPage> done)
        {
            if (!deviceBrowser.HasScanned || forceDeviceRescan)
            {
                forceDeviceRescan = false;
                DeviceScanResult scan = null;
                yield return DeviceFolderScanner.Scan(r => scan = r);
                if (scan == null)
                {
                    done?.Invoke(new CatalogPage { Message = "扫描头显文件失败，点此重试" });
                    yield break;
                }
                deviceBrowser.ApplyScan(scan);
                if (!string.IsNullOrEmpty(scan.Error) && scan.Root.TotalMediaCount == 0)
                {
                    done?.Invoke(new CatalogPage { Message = scan.Error });
                    yield break;
                }
            }
            var page = new CatalogPage();
            var items = deviceBrowser.BuildCurrentPageItems(out _);
            page.Items.AddRange(items);
            done?.Invoke(page);
        }

        void OpenDeviceFolderMedia(CatalogMedia media)
        {
            if (media == null) return;
            if (media.Group == DeviceFolderRules.FolderGroup)
            {
                if (!InDeviceFolders) return;
                if (deviceBrowser.Enter(media.Value, media.Title, Offset))
                    RefreshDeviceFolderView(rescan: false);
                return;
            }

            var kind = media.DeviceKind != DeviceMediaKind.Other
                ? media.DeviceKind
                : DeviceFolderRules.ClassifyFilename(media.Title);

            if (kind == DeviceMediaKind.Archive)
            {
                var siblings = deviceBrowser.GetAllCurrentFolderMediaByKind(DeviceMediaKind.Archive);
                if (siblings.Count == 0 && State?.Items != null) siblings.AddRange(State.Items);
                OpenDeviceComicArchive(media, siblings);
                return;
            }
            if (kind == DeviceMediaKind.Music)
            {
                var siblings = deviceBrowser.GetAllCurrentFolderMediaByKind(DeviceMediaKind.Music);
                if (siblings.Count == 0 && State?.Items != null) siblings.AddRange(State.Items);
                PlayDeviceAudio(media, siblings, deviceBrowser.Caption);
                return;
            }
            if (kind == DeviceMediaKind.Photo)
            {
                if (media.PhotoId <= 0) media.PhotoId = 1_000_001;
                OpenPhoto(media);
                return;
            }

            // Video: build natural-sorted playlist of all videos in this folder (or recent list when opened from 最近播放).
            List<CatalogMedia> playable;
            if (InDeviceFolders)
            {
                playable = deviceBrowser.GetAllCurrentFolderMediaByKind(DeviceMediaKind.Video);
            }
            else
            {
                playable = new List<CatalogMedia>();
                if (State?.Items != null)
                {
                    for (int i = 0; i < State.Items.Count; i++)
                    {
                        var it = State.Items[i];
                        if (it != null && it.Source == DeviceFolderRules.SourceId && string.IsNullOrEmpty(it.Group))
                            playable.Add(it);
                    }
                }
            }
            if (!playable.Exists(m => m != null && m.Key == media.Key))
                playable.Insert(0, media);
            Repository.RecordDeviceFolderRecent(media);
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(media, null, false, -1, playable);
        }

        void BindDeviceThumbnail(RawImage target, CatalogMedia item)
        {
            if (!target || item == null) return;
            string key = item.Key;
            deviceThumbTargets[target] = key;
            if (deviceThumbCache.TryGetValue(key, out var cached) && cached)
            {
                TouchDeviceThumbLru(key);
                target.texture = cached;
                target.gameObject.SetActive(true);
                return;
            }
            target.texture = null;
            target.gameObject.SetActive(false);
            var kind = item.DeviceKind != DeviceMediaKind.Other
                ? item.DeviceKind
                : DeviceFolderRules.ClassifyFilename(item.Title);
            if (kind != DeviceMediaKind.Video && kind != DeviceMediaKind.Photo) return;
            if (!deviceThumbInFlight.Add(key)) return;
            deviceThumbCts ??= new CancellationTokenSource();
            StartCoroutine(LoadDeviceThumbnailRoutine(key, item.DeviceContentUri, item.DeviceFilePath, kind, deviceThumbCts.Token));
        }

        void UnbindDeviceThumbnail(RawImage target)
        {
            if (!target) return;
            deviceThumbTargets.Remove(target);
        }

        IEnumerator LoadDeviceThumbnailRoutine(string key, string contentUri, string filePath, DeviceMediaKind kind, CancellationToken token)
        {
            Texture2D tex = null;
            yield return DeviceFolderScanner.LoadLocalTexture(contentUri, filePath, kind, 360, thumbnail: true, t => tex = t, token);
            deviceThumbInFlight.Remove(key);
            if (token.IsCancellationRequested || !this)
            {
                if (tex) Destroy(tex);
                yield break;
            }
            if (!tex) yield break;

            if (deviceThumbCache.TryGetValue(key, out var old) && old)
                Destroy(old);
            deviceThumbCache[key] = tex;
            TouchDeviceThumbLru(key);
            EvictDeviceThumbCache();

            foreach (var kv in deviceThumbTargets)
            {
                if (kv.Key && kv.Value == key)
                {
                    kv.Key.texture = tex;
                    kv.Key.gameObject.SetActive(true);
                }
            }
        }

        void TouchDeviceThumbLru(string key)
        {
            deviceThumbLru.Remove(key);
            deviceThumbLru.AddLast(key);
        }

        void EvictDeviceThumbCache()
        {
            while (deviceThumbLru.Count > MaxDeviceThumbCache)
            {
                string victim = deviceThumbLru.First.Value;
                deviceThumbLru.RemoveFirst();
                if (!deviceThumbCache.TryGetValue(victim, out var tex)) continue;
                deviceThumbCache.Remove(victim);
                foreach (var kv in deviceThumbTargets)
                {
                    if (kv.Key && kv.Value == victim)
                    {
                        kv.Key.texture = null;
                        kv.Key.gameObject.SetActive(false);
                    }
                }
                if (tex) Destroy(tex);
            }
        }

        void DisposeDeviceThumbnails()
        {
            if (deviceThumbCts != null)
            {
                deviceThumbCts.Cancel();
                deviceThumbCts.Dispose();
                deviceThumbCts = null;
            }
            deviceThumbInFlight.Clear();
            deviceThumbTargets.Clear();
            deviceThumbLru.Clear();
            foreach (var kv in deviceThumbCache)
                if (kv.Value) Destroy(kv.Value);
            deviceThumbCache.Clear();
        }

        sealed class FolderCells : BaseLoopScrollDataSource
        {
            sealed class Row
            {
                public CatalogMedia Item;
                public RectTransform Folder;
                public TMP_Text File, Name, Kind, Size;
            }
            readonly Dictionary<Transform, Row> rows = new();
            readonly CatalogHomeView home;
            public FolderCells(CatalogHomeView owner) : base(owner, null, owner.pool) => home = owner;

            public override GameObject GetObject(int index)
            {
                if (pool.Count != 0) return base.GetObject(index);
                float width = home.layout.cellSize.x;
                var row = new Row();
                var root = Rect(parentPool, "PC entry");
                var surface = RoundedSurface(root, new Color(1, 1, 1, .08f), 16);
                var button = AttachButton(root, surface);
                var hover = root.gameObject.AddComponent<ButtonHoverColorEffect>();
                hover.normalColor = surface.color;
                hover.hoverColor = new Color(1, 1, 1, .21f);
                hover.fadeDuration = .1f;
                button.onClick.AddListener(() => { if (home.InFolderList && !home.InFolderGrid && row.Item != null) home.Open(row.Item); });
                row.Folder = Rect(root, "Directory");
                Box(row.Folder, 28, 21, 44, 44);
                FolderGlyph(row.Folder, 44, new Color(1, .78f, .34f));
                row.File = Label("Video", 28, 44, 29);
                row.File.alignment = TextAlignmentOptions.Center;
                row.File.text = "▶";
                row.Name = Label("Name", 100, width - 560, home.Style.titleSize + 4);
                row.Name.font = home.Style.cardTemplate.Title.font;
                row.Kind = Label("Type", width - 422, 168, home.Style.labelSize);
                row.Size = Label("Size", width - 220, 186, home.Style.labelSize);
                row.Kind.color = row.Size.color = home.Style.muted;
                rows.Add(root, row);
                return root.gameObject;

                TMP_Text Label(string id, float x, float w, float size)
                {
                    var label = PanelText(root, id, "", size, home.Style.ink);
                    Box(label.rectTransform, x, 0, w, FolderRowHeight);
                    return label;
                }
            }

            public override void ProvideData(Transform cell, int index)
            {
                var row = rows[cell];
                var item = row.Item = home.State.Items[index];
                bool folder = item.Group == AvmFolderBrowser.Tab ||
                    item.Group == RemoteMediaRules.CloudDriveFolderGroup ||
                    item.Group == DeviceFolderRules.FolderGroup ||
                    item.Group == SmbRules.FolderGroup;
                string prefix = home.InCloudDrive ? "Cloud " : item.Source == SmbRules.SourceId ? "SMB " : item.Source == DeviceFolderRules.SourceId ? "Device " : "PC ";
                cell.name = prefix + (folder ? "folder " : "file ") + index;
                row.Folder.gameObject.SetActive(folder);
                row.File.gameObject.SetActive(!folder);
                row.Name.text = item.Title;
                int dot = (item.Title ?? "").LastIndexOf('.');
                string ext = dot >= 0 && dot < item.Title.Length - 1 ? item.Title.Substring(dot + 1).ToUpperInvariant() : "视频";
                bool isMusic = !folder && LoungeRules.IsMusic(item.Title);
                bool isArchive = !folder && LoungeRules.IsArchive(item.Title);
                bool isPic = !folder && LoungeRules.IsPicture(item.Title);
                row.File.text = isMusic ? "♪" : isArchive ? "漫" : isPic ? "图" : item.Native ? "3D" : "▶";
                string kindText = folder ? (item.Group == SmbRules.FolderGroup && !string.IsNullOrEmpty(item.Author) ? item.Author : "文件夹")
                    : isMusic ? $"音乐 · {ext}" : isArchive ? $"漫画 · {ext}" : isPic ? $"图片 · {ext}" : ext;
                if (!folder && home.InPcRecent && item.Source == DeviceFolderRules.SourceId)
                    kindText = "头显 · " + kindText;
                row.Kind.text = kindText;
                row.Size.text = folder
                    ? (item.FolderOffline ? "磁盘离线" : (item.Group == DeviceFolderRules.FolderGroup ? (item.Author ?? "") : ""))
                    : FormatSize(item.FileBytes);
            }

            public override void ReturnObject(Transform cell)
            {
                rows[cell].Item = null;
                base.ReturnObject(cell);
            }

            static string FormatSize(long bytes) => FormatFolderFileSize(bytes);
        }

        static string FormatFolderFileSize(long bytes)
        {
            if (bytes <= 0) return "";
            if (bytes >= 1_000_000_000) return (bytes / 1e9).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1_000_000) return (bytes / 1e6).ToString("0.##", CultureInfo.InvariantCulture) + " MB";
            if (bytes >= 1000) return (bytes / 1e3).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            return bytes + " B";
        }

        sealed class FolderGridCells : BaseLoopScrollDataSource
        {
            static Texture2D transparentPlaceholder;
            static Texture2D TransparentPlaceholder
            {
                get
                {
                    if (!transparentPlaceholder)
                    {
                        transparentPlaceholder = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                        transparentPlaceholder.SetPixel(0, 0, new Color(0f, 0f, 0f, 0f));
                        transparentPlaceholder.Apply(false, true);
                    }
                    return transparentPlaceholder;
                }
            }

            sealed class Tile
            {
                public CatalogMedia Item;
                public TMP_Text Title, Meta, PlayBadge;
                public RawImage Cover;
                public RectTransform Folder;
            }

            readonly Dictionary<Transform, Tile> tiles = new();
            readonly CatalogHomeView home;
            public FolderGridCells(CatalogHomeView owner) : base(owner, null, owner.pool) => home = owner;

            public override GameObject GetObject(int index)
            {
                if (pool.Count != 0) return base.GetObject(index);
                var tile = new Tile();
                var root = Rect(parentPool, "Folder grid tile");
                var size = home.layout.cellSize;
                float frameW = size.x - 24f;
                float frameH = size.y - 96f;
                var surface = RoundedSurface(root, new Color(1, 1, 1, .07f), 20);
                var hover = root.gameObject.AddComponent<ButtonHoverColorEffect>();
                hover.normalColor = surface.color;
                hover.hoverColor = new Color(1, 1, 1, .2f);
                hover.fadeDuration = .1f;
                AttachButton(root, surface).onClick.AddListener(() =>
                {
                    if (home.InFolderGrid && tile.Item != null) home.Open(tile.Item);
                });

                var frame = Rect(root, "Preview");
                Box(frame, 12f, 12f, frameW, frameH);
                RoundedSurface(frame, new Color(0f, 0f, 0f, .28f), 14f, false);
                frame.gameObject.AddComponent<RectMask2D>();

                tile.PlayBadge = PanelText(frame, "PlayBadge", "▶", 44f, new Color(1f, 1f, 1f, .42f), true);
                Stretch(tile.PlayBadge.rectTransform);

                tile.Cover = Rect(frame, "Thumbnail").gameObject.AddComponent<RawImage>();
                Stretch(tile.Cover.rectTransform);
                tile.Cover.raycastTarget = false;
                var fitter = tile.Cover.gameObject.AddComponent<AspectRatioFitter>();
                fitter.aspectMode = AspectRatioFitter.AspectMode.EnvelopeParent;
                fitter.aspectRatio = 16f / 9f;

                tile.Folder = Rect(frame, "Directory");
                Box(tile.Folder, (frameW - 88f) * .5f, (frameH - 88f) * .5f, 88f, 88f);
                FolderGlyph(tile.Folder, 88f, new Color(1f, .78f, .34f));

                tile.Title = PanelText(root, "Name", "", home.Style.titleSize, home.Style.ink);
                tile.Title.font = home.Style.cardTemplate.Title.font;
                tile.Title.textWrappingMode = TextWrappingModes.Normal;
                tile.Title.overflowMode = SafeEllipsis(tile.Title.font);
                tile.Title.maxVisibleLines = 2;
                Box(tile.Title.rectTransform, 14f, frameH + 18f, size.x - 28f, 44f);

                tile.Meta = PanelText(root, "Meta", "", Mathf.Max(15f, home.Style.labelSize - 3f), home.Style.muted);
                tile.Meta.textWrappingMode = TextWrappingModes.NoWrap;
                tile.Meta.overflowMode = SafeEllipsis(tile.Meta.font);
                Box(tile.Meta.rectTransform, 14f, size.y - 30f, size.x - 28f, 24f);

                tiles.Add(root, tile);
                return root.gameObject;
            }

            public override void ProvideData(Transform cell, int index)
            {
                var tile = tiles[cell];
                var item = tile.Item = home.State.Items[index];
                bool folder = item.Group == AvmFolderBrowser.Tab ||
                    item.Group == RemoteMediaRules.CloudDriveFolderGroup ||
                    item.Group == DeviceFolderRules.FolderGroup ||
                    item.Group == SmbRules.FolderGroup;
                string prefix = home.InCloudDrive ? "Cloud " : item.Source == SmbRules.SourceId ? "SMB " : item.Source == DeviceFolderRules.SourceId ? "Device " : "PC ";
                cell.name = prefix + (folder ? "folder " : "file ") + index;

                tile.Title.text = item.Title;
                if (folder)
                {
                    tile.Meta.text = item.FolderOffline
                        ? "磁盘离线"
                        : ((item.Group == DeviceFolderRules.FolderGroup || item.Group == SmbRules.FolderGroup) && !string.IsNullOrEmpty(item.Author) ? item.Author : "文件夹");
                    tile.Folder.gameObject.SetActive(true);
                    tile.PlayBadge.gameObject.SetActive(false);
                    tile.Cover.gameObject.SetActive(false);
                    home.Network.Covers.Unbind(tile.Cover);
                    home.UnbindDeviceThumbnail(tile.Cover);
                    home.UnbindSmbThumbnail(tile.Cover);
                    return;
                }

                int dot = (item.Title ?? "").LastIndexOf('.');
                string ext = dot >= 0 && dot < item.Title.Length - 1 ? item.Title.Substring(dot + 1).ToUpperInvariant() : "视频";
                bool isMusic = LoungeRules.IsMusic(item.Title);
                bool isArchive = LoungeRules.IsArchive(item.Title);
                bool isPic = LoungeRules.IsPicture(item.Title);
                string kindTag = isMusic ? $"音乐 · {ext}" : isArchive ? $"漫画 · {ext}" : isPic ? $"图片 · {ext}" :
                    item.Native ? $"原生 3D · {ext}" : ext;
                if (home.InPcRecent && item.Source == DeviceFolderRules.SourceId)
                    kindTag = "头显 · " + kindTag;
                string sizeTxt = FormatFolderFileSize(item.FileBytes);
                tile.Meta.text = string.IsNullOrEmpty(sizeTxt) ? kindTag : $"{kindTag}  ·  {sizeTxt}";
                tile.Folder.gameObject.SetActive(false);
                tile.PlayBadge.text = isMusic ? "♪" : isArchive ? "漫" : isPic ? "图" : "▶";
                tile.PlayBadge.gameObject.SetActive(true);

                if (item.Source == DeviceFolderRules.SourceId)
                {
                    home.Network.Covers.Unbind(tile.Cover);
                    home.UnbindSmbThumbnail(tile.Cover);
                    home.BindDeviceThumbnail(tile.Cover, item);
                    return;
                }
                if (item.Source == SmbRules.SourceId)
                {
                    home.Network.Covers.Unbind(tile.Cover);
                    home.UnbindDeviceThumbnail(tile.Cover);
                    home.BindSmbThumbnail(tile.Cover, item);
                    return;
                }

                home.UnbindDeviceThumbnail(tile.Cover);
                home.UnbindSmbThumbnail(tile.Cover);
                string coverUrl = "";
                if (home.InPcFolders && item.FileId >= AvmFolderBrowser.FirstFileId && !string.IsNullOrEmpty(item.LibraryId))
                    coverUrl = home.Repository.Avm.Asset(AvmFolderBrowser.VideoThumbPath(item));
                else if (home.InCloudDrive)
                    coverUrl = item.Cover ?? "";

                bool cloudVideo = home.InCloudDrive && item.CloudAuthVersion > 0;
                if (!string.IsNullOrEmpty(coverUrl) || cloudVideo)
                {
                    tile.Cover.gameObject.SetActive(true);
                    home.Network.Covers.Bind(tile.Cover, coverUrl, TransparentPlaceholder, cloudVideo ? item : null);
                }
                else
                {
                    tile.Cover.gameObject.SetActive(false);
                    home.Network.Covers.Unbind(tile.Cover);
                }
            }

            public override void ReturnObject(Transform cell)
            {
                var tile = tiles[cell];
                tile.Item = null;
                if (home.Network) home.Network.Covers.Unbind(tile.Cover);
                home.UnbindDeviceThumbnail(tile.Cover);
                home.UnbindSmbThumbnail(tile.Cover);
                tile.Cover.texture = null;
                base.ReturnObject(cell);
            }
        }
    }
}
