using System;
using System.Collections.Generic;
using System.Globalization;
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
            layout.spacing = InFolderList ? new Vector2(0f, 9f) : new Vector2(ActiveGutter, Style.rowGap);
            layout.cellSize = InFolderList
                ? new Vector2(Style.panel.x - 2 * (Style.gridInset + Style.cellInset), FolderRowHeight)
                : new Vector2(ActiveCellWidth, ActiveCoverHeight + Style.captionHeight);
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
            float left = Style.inset, right = Style.panel.x - Style.inset - reserve;
            At(header, "视频查看", () => SwitchFolderTab(AvmFolderBrowser.Tab), left, y, 132, height, !InPhotos && !InPcRecent);
            At(header, "图片查看", () => SwitchFolderTab(AvmFolderBrowser.Photos), left + 146, y, 132, height, InPhotos);
            At(header, "最近播放", () => SwitchFolderTab(AvmFolderBrowser.Recent), left + 292, y, 132, height, InPcRecent);
            left += 446;

            float x = Style.gridInset + Style.cellInset, w = Style.panel.x - x * 2;
            if (InPcRecent)
            {
                var recentPath = PanelText(header, "Folder path", "PC 文件夹  /  最近播放", Style.headingSize, Style.ink);
                recentPath.font = Style.cardTemplate.Title.font;
                Box(recentPath.rectTransform, left, y - 4, right - left - 166, height + 8);
                if (State.Items.Count > 0)
                {
                    At(header, "清空记录", () => Confirm(
                        "清空 PC 文件夹最近播放记录？\n仅清理头显本地记录，不影响电脑原文件与 AVM 片匣历史。",
                        () =>
                        {
                            Repository.ClearPcFolderRecent();
                            UpdateCached();
                            DrawGrid(false);
                            Clear(header);
                            BuildToolbar();
                            Feedback("已清空 PC 文件夹最近播放");
                        }), right - 140, y, 140, height);
                }
                if (PcFolderGridMode)
                    Column("Name", $"共 {State.Items.Count} 条（仅记录头显本地播放的 PC 文件夹视频）", 0, w - 220);
                else
                {
                    Column("Name", $"名称    ·    共 {State.Items.Count} 条（仅记录头显本地播放的 PC 文件夹视频）", 100, w - 760);
                    Column("Type", "类型", w - 620, 168);
                    Column("Size", "大小", w - 420, 186);
                }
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
            Box(path.rectTransform, left, y - 4, right - left - 534, height + 8);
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
                Column("Photos", State.Loaded ? $"共 {folders.Total} 项    ·    打开图片后可切换电脑 3D / 端侧 3D" : "图片查看", 0, w);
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
                bool folder = item.Group == AvmFolderBrowser.Tab || item.Group == RemoteMediaRules.CloudDriveFolderGroup;
                cell.name = (home.InCloudDrive ? "Cloud " : "PC ") + (folder ? "folder " : "file ") + index;
                row.Folder.gameObject.SetActive(folder);
                row.File.gameObject.SetActive(!folder);
                row.Name.text = item.Title;
                int dot = (item.Title ?? "").LastIndexOf('.');
                string ext = dot >= 0 && dot < item.Title.Length - 1 ? item.Title.Substring(dot + 1).ToUpperInvariant() : "视频";
                bool isMusic = !folder && LoungeRules.IsMusic(item.Title);
                bool isArchive = !folder && LoungeRules.IsArchive(item.Title);
                bool isPic = !folder && LoungeRules.IsPicture(item.Title);
                row.File.text = isMusic ? "♪" : isArchive ? "漫" : isPic ? "图" : "▶";
                row.Kind.text = folder ? "文件夹" : isMusic ? $"音乐 · {ext}" : isArchive ? $"漫画 · {ext}" : isPic ? $"漫画页 · {ext}" : ext;
                row.Size.text = folder ? (item.FolderOffline ? "磁盘离线" : "") : FormatSize(item.FileBytes);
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
                bool folder = item.Group == AvmFolderBrowser.Tab || item.Group == RemoteMediaRules.CloudDriveFolderGroup;
                cell.name = (home.InCloudDrive ? "Cloud " : "PC ") + (folder ? "folder " : "file ") + index;

                tile.Title.text = item.Title;
                if (folder)
                {
                    tile.Meta.text = item.FolderOffline ? "磁盘离线" : "文件夹";
                    tile.Folder.gameObject.SetActive(true);
                    tile.PlayBadge.gameObject.SetActive(false);
                    tile.Cover.gameObject.SetActive(false);
                    home.Network.Covers.Unbind(tile.Cover);
                    return;
                }

                int dot = (item.Title ?? "").LastIndexOf('.');
                string ext = dot >= 0 && dot < item.Title.Length - 1 ? item.Title.Substring(dot + 1).ToUpperInvariant() : "视频";
                bool isMusic = LoungeRules.IsMusic(item.Title);
                bool isArchive = LoungeRules.IsArchive(item.Title);
                bool isPic = LoungeRules.IsPicture(item.Title);
                string kindTag = isMusic ? $"音乐 · {ext}" : isArchive ? $"漫画 · {ext}" : isPic ? $"漫画页 · {ext}" : ext;
                string sizeTxt = FormatFolderFileSize(item.FileBytes);
                tile.Meta.text = string.IsNullOrEmpty(sizeTxt) ? kindTag : $"{kindTag}  ·  {sizeTxt}";
                tile.Folder.gameObject.SetActive(false);
                tile.PlayBadge.text = isMusic ? "♪" : isArchive ? "漫" : isPic ? "图" : "▶";
                tile.PlayBadge.gameObject.SetActive(true);

                string coverUrl = "";
                if (home.InPcFolders && item.FileId >= AvmFolderBrowser.FirstFileId && !string.IsNullOrEmpty(item.LibraryId))
                    coverUrl = home.Repository.Avm.Asset(AvmFolderBrowser.VideoThumbPath(item));
                else if (home.InCloudDrive)
                    coverUrl = item.Cover ?? "";

                if (!string.IsNullOrEmpty(coverUrl))
                {
                    tile.Cover.gameObject.SetActive(true);
                    home.Network.Covers.Bind(tile.Cover, coverUrl, TransparentPlaceholder);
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
                tile.Cover.texture = null;
                base.ReturnObject(cell);
            }
        }
    }
}
