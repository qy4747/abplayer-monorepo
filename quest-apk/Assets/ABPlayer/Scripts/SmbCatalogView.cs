using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        sealed class SmbNavState
        {
            sealed class Frame
            {
                public string Share = "";
                public string RelativePath = "";
                public int Page = 1;
                public float Offset;
            }

            readonly Stack<Frame> history = new();
            public string ServerId = "";
            public string Share = "";
            public string RelativePath = "";
            public int Page = 1;
            public int Total;
            public int TotalPages = 1;
            public bool HasPrevious;
            public bool HasNext;
            public bool Truncated;
            public SmbSortMode Sort = SmbSortMode.NameAsc;
            public bool ShowRecent;

            public bool IsAtServerRoot => string.IsNullOrEmpty(Share);
            public bool CanGoUp => history.Count > 0 || !string.IsNullOrEmpty(RelativePath) || !string.IsNullOrEmpty(Share);

            public void EnsureServer(SmbServerEntry server)
            {
                if (server == null)
                {
                    Reset("", "");
                    return;
                }
                if (string.Equals(ServerId, server.Id, StringComparison.Ordinal)) return;
                Reset(server.Id, server.DefaultShare ?? "");
            }

            public void Reset(string serverId, string initialShare)
            {
                history.Clear();
                ServerId = serverId ?? "";
                Share = initialShare ?? "";
                RelativePath = "";
                Page = 1;
                Total = 0;
                TotalPages = 1;
                HasPrevious = false;
                HasNext = false;
                Truncated = false;
            }

            public void EnterShare(string shareName, float currentOffset)
            {
                history.Push(new Frame { Share = Share, RelativePath = RelativePath, Page = Page, Offset = currentOffset });
                Share = shareName ?? "";
                RelativePath = "";
                Page = 1;
            }

            public void EnterDirectory(string relativePath, float currentOffset)
            {
                history.Push(new Frame { Share = Share, RelativePath = RelativePath, Page = Page, Offset = currentOffset });
                RelativePath = relativePath ?? "";
                Page = 1;
            }

            public float Up()
            {
                if (history.Count > 0)
                {
                    var prev = history.Pop();
                    Share = prev.Share;
                    RelativePath = prev.RelativePath;
                    Page = Math.Max(1, prev.Page);
                    return prev.Offset;
                }
                Page = 1;
                if (SmbRules.TryGetParentRelativePath(RelativePath, out string parent))
                {
                    RelativePath = parent;
                    return 0f;
                }
                Share = "";
                RelativePath = "";
                return 0f;
            }

            public bool ChangePage(int delta)
            {
                int next = Mathf.Clamp(Page + delta, 1, Mathf.Max(1, TotalPages));
                if (next == Page) return false;
                Page = next;
                return true;
            }

            public bool ChangeSort(SmbSortMode nextSort)
            {
                if (Sort == nextSort) return false;
                Sort = nextSort;
                Page = 1;
                return true;
            }

            public string Caption(string serverName)
            {
                string head = string.IsNullOrWhiteSpace(serverName) ? "SMB" : serverName;
                if (ShowRecent) return head + "  /  最近播放";
                if (string.IsNullOrEmpty(Share)) return head + "  /  共享列表";
                if (string.IsNullOrEmpty(RelativePath)) return head + "  /  " + Share;
                return head + "  /  " + Share + "  /  " + RelativePath.Replace("/", " / ");
            }
        }

        readonly SmbNavState smbNav = new();
        IReadOnlyList<CatalogMedia> smbDirectoryVideos;
        Coroutine smbDiscoveryCoroutine;
        int smbDiscoverySeq;

        const int MaxSmbThumbCache = 48;
        const int MaxConcurrentSmbThumbs = 2;
        readonly Dictionary<string, Texture2D> smbThumbCache = new(StringComparer.Ordinal);
        readonly LinkedList<string> smbThumbLru = new();
        readonly HashSet<string> smbThumbInFlight = new(StringComparer.Ordinal);
        readonly HashSet<string> smbThumbFailed = new(StringComparer.Ordinal);
        readonly Dictionary<RawImage, string> smbThumbTargets = new();
        readonly Queue<(string key, string serverId, string share, string path, bool isImage)> smbThumbQueue = new();
        int smbThumbActiveLoads;
        int smbThumbGeneration;

        public bool InSmbFolders => InPcFolders && State.Tab == SmbRules.Tab;

        void CleanupSmbPopupState()
        {
#if ABPLAYER_PICO
            smbDiscoverySeq++;
            Network?.SmbClient?.CancelActiveDiscovery();
            if (smbDiscoveryCoroutine != null)
            {
                StopCoroutine(smbDiscoveryCoroutine);
                smbDiscoveryCoroutine = null;
            }
#endif
        }

        void OnSmbServersChanged()
        {
            smbDirectoryVideos = null;
            DisposeSmbThumbnails();
            if (!ready) return;
            var key = AvmFolderBrowser.Tab + "/" + SmbRules.Tab;
            if (states.TryGetValue(key, out var st)) st.Invalidate();
            if (InSmbFolders)
            {
                if (visible) Show();
                else rebuildOnReturn = true;
            }
        }

        void BuildSmbToolbar(float left, float y, float height, float right, float x, float w)
        {
            var store = Network.SmbServers;
            var active = store.ActiveServer;
            if (active != null) smbNav.EnsureServer(active);

            if (active != null && store.Servers.Count > 1)
            {
                var picker = At(header, active.Name, OpenSmbServerPicker, left, y, 180, height);
                if (Style.dropdownChevron) AddDropdownChevron(picker, 180f);
                left += 192;
            }
            else if (active != null)
            {
                var tag = PanelText(header, "SmbServerName", active.Name, Style.labelSize, Style.ink);
                tag.textWrappingMode = TextWrappingModes.NoWrap;
                tag.overflowMode = SafeEllipsis(tag.font);
                Box(tag.rectTransform, left, y, 150, height);
                left += 160;
            }

            if (!smbNav.ShowRecent && active != null && smbNav.CanGoUp)
            {
                At(header, "上一级", BackSmbFolder, left, y, 96, height);
                left += 106;
                At(header, "共享列表", () =>
                {
                    smbNav.Reset(active.Id, "");
                    Reload();
                }, left, y, 114, height);
                left += 124;
            }

            At(header, "管理 SMB", () => OpenSmbManagerPopup(0), right - 126, y, 126, height, active == null);
            right -= 138;

            if (smbNav.ShowRecent)
            {
                if (store.Recents.Count > 0)
                {
                    At(header, "清空记录", () => Confirm(
                        "清空 SMB 最近播放记录？（仅清理头显本地记录，不影响 NAS 文件）", () =>
                        {
                            store.ClearRecents();
                            Reload();
                            Feedback("已清空 SMB 最近播放");
                        }), right - 126, y, 126, height);
                }
            }
            else if (active != null)
            {
                At(header, "刷新", () =>
                {
                    if (!State.Loading)
                    {
                        Network.SmbClient.ClearTransientCaches();
                        smbThumbFailed.Clear();
                        Reload();
                    }
                }, right - 88, y, 88, height);
                right -= 100;

                if (smbNav.HasNext)
                {
                    At(header, "下一页", () => { if (!State.Loading && smbNav.ChangePage(1)) Reload(); },
                        right - 96, y, 96, height);
                    right -= 106;
                }
                if (State.Loaded && (smbNav.HasPrevious || smbNav.HasNext))
                {
                    var pg = PanelText(header, "SmbPage", $"{smbNav.Page} / {smbNav.TotalPages}", Style.labelSize, Style.muted, true);
                    Box(pg.rectTransform, right - 86, y, 86, height);
                    right -= 92;
                }
                if (smbNav.HasPrevious)
                {
                    At(header, "上一页", () => { if (!State.Loading && smbNav.ChangePage(-1)) Reload(); },
                        right - 96, y, 96, height);
                    right -= 106;
                }
            }

            // Row 2: mode toggle (browse / recent) + path breadcrumb + sort + grid/list toggle
            float row2Left = x;
            At(header, "浏览", () => { if (smbNav.ShowRecent) { smbNav.ShowRecent = false; Reload(); } },
                row2Left, 102, 84, height, !smbNav.ShowRecent);
            At(header, "历史", () => { if (!smbNav.ShowRecent) { smbNav.ShowRecent = true; Reload(); } },
                row2Left + 92, 102, 84, height, smbNav.ShowRecent);
            row2Left += 192;

            float row2Right = x + w;
            At(header, "列表", () => SetPcFolderGridMode(false), row2Right - 90, 102, 88, height, !PcFolderGridMode);
            At(header, "封面", () => SetPcFolderGridMode(true), row2Right - 186, 102, 88, height, PcFolderGridMode);
            row2Right -= 200;

            bool canSort = !smbNav.ShowRecent && active != null;
            if (canSort)
            {
                var sortBtn = At(header, SmbSortLabel(smbNav.Sort), OpenSmbSortPicker, row2Right - 184, 102, 184, height);
                if (Style.dropdownChevron) AddDropdownChevron(sortBtn, 184f);
                row2Right -= 198;
            }

            string caption = active == null
                ? "点击右上角「管理 SMB」扫描局域网或添加 NAS"
                : smbNav.ShowRecent
                    ? $"最近播放 · 共 {State.Items.Count} 条"
                    : State.Loaded
                        ? (smbNav.Truncated
                            ? $"{smbNav.Caption(active.Name)}    ·    已显示前 {smbNav.Total} 项（目录未读全）"
                            : $"{smbNav.Caption(active.Name)}    ·    共 {smbNav.Total} 项")
                        : smbNav.Caption(active.Name);
            var pathLbl = PanelText(header, "SmbPath", caption, Style.labelSize, Style.muted);
            pathLbl.textWrappingMode = TextWrappingModes.NoWrap;
            pathLbl.overflowMode = SafeEllipsis(pathLbl.font);
            Box(pathLbl.rectTransform, row2Left, 102, Mathf.Max(140f, row2Right - row2Left - 12f), height);
        }

        static string SmbSortLabel(SmbSortMode sort) => sort switch
        {
            SmbSortMode.NameDesc => "名称降序",
            SmbSortMode.Newest => "修改新到旧",
            SmbSortMode.Oldest => "修改旧到新",
            SmbSortMode.SizeDesc => "文件大到小",
            _ => "名称升序"
        };

        void OpenSmbSortPicker()
        {
            var opts = new (string id, string label)[]
            {
                (SmbSortMode.NameAsc.ToString(), SmbSortLabel(SmbSortMode.NameAsc)),
                (SmbSortMode.NameDesc.ToString(), SmbSortLabel(SmbSortMode.NameDesc)),
                (SmbSortMode.Newest.ToString(), SmbSortLabel(SmbSortMode.Newest)),
                (SmbSortMode.Oldest.ToString(), SmbSortLabel(SmbSortMode.Oldest)),
                (SmbSortMode.SizeDesc.ToString(), SmbSortLabel(SmbSortMode.SizeDesc))
            };
            Choose("SMB 排序", opts, smbNav.Sort.ToString(), id =>
            {
                ClosePopup();
                if (Enum.TryParse(id, out SmbSortMode mode) && smbNav.ChangeSort(mode)) Reload();
            });
        }

        string SmbEmptyMessage()
        {
            var store = Network.SmbServers;
            if (store.IsVaultLocked) return "系统密钥库暂时不可用，已锁定凭据保护\n请点击「管理 SMB」重试解锁";
            if (smbNav.ShowRecent) return "暂无 SMB 最近播放记录";
            if (store.Servers.Count == 0) return "尚未添加 SMB 局域网服务器\n点击右上角「管理 SMB」扫描局域网 NAS 或手动添加（支持 SMB2 / SMB3）";
            return smbNav.IsAtServerRoot
                ? "未枚举到可用磁盘共享\n可在「管理 SMB → 编辑」中手动填写共享名称（如 video / movies）"
                : "当前 SMB 目录中没有子文件夹或可播放视频";
        }

        IEnumerator BrowseSmbFolders(CatalogBrowseState state, Action<CatalogPage> done)
        {
            var store = Network.SmbServers;
            smbDirectoryVideos = null;
            if (smbNav.ShowRecent)
            {
                var rp = new CatalogPage();
                for (int i = 0; i < store.Recents.Count; i++)
                {
                    var r = store.Recents[i];
                    var srv = store.FindById(r.ServerId);
                    if (srv == null) continue;
                    bool vr = RemoteMediaRules.TryDetectVrAndStereoFromFilename(r.Title, out string proj, out string layout);
                    rp.Items.Add(new CatalogMedia
                    {
                        Source = SmbRules.SourceId,
                        Uri = SmbRules.BuildCatalogItemUri(r.ServerId, r.Share, r.RelativePath),
                        Value = r.RelativePath,
                        Title = r.Title,
                        Author = $"{srv.Name} / {r.Share}",
                        FileBytes = r.FileBytes,
                        Projection = proj,
                        Layout = layout,
                        Native = vr && (layout == "sbs" || layout == "tb")
                    });
                }
                done?.Invoke(rp);
                yield break;
            }

            var active = store.ActiveServer;
            if (active == null)
            {
                done?.Invoke(new CatalogPage());
                yield break;
            }

            smbNav.EnsureServer(active);
            int version = state.Version;
            SmbBrowseResult res = null;
            yield return Network.SmbClient.Browse(
                active, smbNav.Share, smbNav.RelativePath, smbNav.Page, smbNav.Sort,
                r => res = r,
                () => state.Version != version);
            if (state.Version != version) yield break;

            if (res == null || !string.IsNullOrEmpty(res.Error))
            {
                done?.Invoke(new CatalogPage { Message = res?.Error ?? "加载 SMB 目录失败" });
                yield break;
            }

            smbDirectoryVideos = res.DirectoryVideos;
            smbNav.Page = res.Page;
            smbNav.Total = res.Total;
            smbNav.TotalPages = res.TotalPages;
            smbNav.HasPrevious = res.HasPrevious;
            smbNav.HasNext = res.HasNext;
            smbNav.Truncated = res.Truncated;

            var page = new CatalogPage();
            page.Items.AddRange(res.Items);
            done?.Invoke(page);
        }

        void OpenSmbMedia(CatalogMedia media)
        {
            if (media == null) return;
            if (media.Group == SmbRules.FolderGroup)
            {
                if (!InSmbFolders) return;
                if (smbNav.IsAtServerRoot)
                    smbNav.EnterShare(media.Value, Offset);
                else
                    smbNav.EnterDirectory(media.Value, Offset);
                State.Invalidate();
                Show();
                return;
            }

            if (SmbRules.TryParseCatalogItemUri(media.Uri, out string serverId, out string share, out string relPath))
                Network.SmbServers.RecordRecent(serverId, share, relPath, media.Title, media.FileBytes);

            var playable = new List<CatalogMedia>();
            if (!smbNav.ShowRecent && smbDirectoryVideos != null && smbDirectoryVideos.Count > 0)
            {
                playable.AddRange(smbDirectoryVideos);
            }
            else if (State?.Items != null)
            {
                for (int i = 0; i < State.Items.Count; i++)
                {
                    var it = State.Items[i];
                    if (it != null && it.Source == SmbRules.SourceId && string.IsNullOrEmpty(it.Group))
                        playable.Add(it);
                }
            }
            if (!playable.Exists(m => m != null && m.Key == media.Key))
                playable.Insert(0, media);
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(media, null, false, -1, playable);
        }

        void BackSmbFolder()
        {
            if (!InSmbFolders || smbNav.ShowRecent || !smbNav.CanGoUp) return;
            State.Invalidate();
            State.Offset = smbNav.Up();
            Show();
        }

        bool DismissSmbOverlay()
        {
            if (visible && InSmbFolders && !smbNav.ShowRecent && smbNav.CanGoUp)
            {
                BackSmbFolder();
                return true;
            }
            return false;
        }

        void OpenSmbServerPicker()
        {
            var store = Network.SmbServers;
            var opts = new (string id, string label)[store.Servers.Count];
            for (int i = 0; i < store.Servers.Count; i++)
                opts[i] = (store.Servers[i].Id, $"{store.Servers[i].Name} ({store.Servers[i].Host})");
            Choose("选择 SMB 服务器", opts, store.ActiveServerId, id =>
            {
                ClosePopup();
                smbNav.ShowRecent = false;
                store.SetActive(id);
                var s = store.FindById(id);
                smbNav.Reset(s?.Id ?? "", s?.DefaultShare ?? "");
                Reload();
            });
        }

        void OpenSmbManagerPopup(int managerPage = 0)
        {
            var store = Network.SmbServers;
            const int perPage = 8;
            int totalPages = Math.Max(1, (store.Servers.Count + perPage - 1) / perPage);
            int curPage = Mathf.Clamp(managerPage, 0, totalPages - 1);
            int startIdx = curPage * perPage;
            int endIdx = Math.Min(store.Servers.Count, startIdx + perPage);
            int pageRows = Math.Max(0, endIdx - startIdx);
            bool showPager = totalPages > 1;
            float panelH = Mathf.Clamp(260f + pageRows * 66f + (store.IsVaultLocked ? 72f : 0f) + (showPager ? 54f : 0f), 340f, 780f);
            var panel = Popup("管理局域网 SMB", panelH);
            float pw = Style.panel.x - 2 * Style.inset;
            var heading = PanelText(panel, "Title", "管理 SMB2/SMB3 局域网服务器（凭据使用硬件密钥库 AES-GCM 加密存储）", Style.headingSize, Style.ink);
            Box(heading.rectTransform, 28, 16, pw - 200, 48);

            float y = 78f;
            if (store.IsVaultLocked)
            {
                var warn = PanelText(panel, "Warn", "密钥库暂时不可用，已锁定写入以防清空既有凭据", Style.labelSize, new Color(1f, .78f, .35f));
                Box(warn.rectTransform, 28, y, pw - 420, 48);
                At(panel, "重试解锁", () => { store.TryRetryUnlockVault(); OpenSmbManagerPopup(curPage); }, pw - 380, y, 160, 48, true);
                At(panel, "重置凭据", () => Confirm("确认清空并重置所有 SMB 加密凭据？此操作不可撤销。", () =>
                {
                    store.ForceResetVault();
                    OpenSmbManagerPopup(0);
                }), pw - 206, y, 160, 48);
                y += 66f;
            }

            At(panel, "扫描局域网 NAS", OpenSmbDiscoveryPopup, 28, y, 220, 50, true);
            At(panel, "+ 手动添加服务器", () => OpenSmbEditorPopup(null), 264, y, 220, 50, true);
            y += 68f;

            for (int i = startIdx; i < endIdx; i++)
            {
                var s = store.Servers[i];
                bool isActive = s.Id == store.ActiveServerId;
                string authBadge = s.AuthMode == SmbRules.AuthGuest ? "访客" : $"账号:{s.Username}";
                string shareBadge = string.IsNullOrEmpty(s.DefaultShare) ? "" : $"/{s.DefaultShare}";
                string addrBadge = SmbRules.FormatHostForAddress(s.Host, s.Port);
                var rowBg = Rect(panel, "SmbRow_" + i);
                Box(rowBg, 28, y, pw - 56, 56);
                RoundedSurface(rowBg, isActive ? new Color(1f, 1f, 1f, .16f) : new Color(1f, 1f, 1f, .07f), 12f, false);

                var lbl = PanelText(rowBg, "Lbl", $"{s.Name}   （smb://{addrBadge}{shareBadge} · {authBadge}）", Style.labelSize, Style.ink);
                lbl.textWrappingMode = TextWrappingModes.NoWrap;
                lbl.overflowMode = SafeEllipsis(lbl.font);
                Box(lbl.rectTransform, 18, 0, pw - 490, 56);

                At(rowBg, isActive ? "当前" : "切换", () =>
                {
                    ClosePopup();
                    smbNav.ShowRecent = false;
                    store.SetActive(s.Id);
                    smbNav.Reset(s.Id, s.DefaultShare ?? "");
                    Reload();
                }, pw - 456, 6, 110, 44, isActive);
                At(rowBg, "编辑", () => OpenSmbEditorPopup(s), pw - 334, 6, 110, 44);
                At(rowBg, "删除", () => Confirm($"删除 SMB 服务器「{s.Name}」？仅移除本地配置与凭据，不影响 NAS 文件。", () =>
                {
                    if (store.TryRemove(s.Id, out string err)) OpenSmbManagerPopup(curPage);
                    else Feedback(err);
                }), pw - 212, 6, 110, 44);
                y += 64f;
            }

            if (store.Servers.Count == 0)
            {
                var empty = PanelText(panel, "Empty", "暂无 SMB 服务器。点击「扫描局域网 NAS」自动发现，或点击「+ 手动添加服务器」输入 IP / 主机名。", Style.labelSize, Style.muted);
                Box(empty.rectTransform, 28, y + 12, pw - 56, 48);
            }
            else if (showPager)
            {
                float pagerY = panelH - 58f;
                if (curPage > 0)
                    At(panel, "上一页", () => OpenSmbManagerPopup(curPage - 1), 28, pagerY, 120, 44);
                var pg = PanelText(panel, "PageInfo", $"第 {curPage + 1} / {totalPages} 页（共 {store.Servers.Count} 台）", Style.labelSize, Style.muted, true);
                Box(pg.rectTransform, 164, pagerY, 260, 44);
                if (curPage + 1 < totalPages)
                    At(panel, "下一页", () => OpenSmbManagerPopup(curPage + 1), 440, pagerY, 120, 44);
            }
        }

        void OpenSmbDiscoveryPopup()
        {
            CleanupSmbPopupState();
            var panel = Popup("扫描局域网 SMB 服务器", 620f);
            float pw = Style.panel.x - 2 * Style.inset;
            var heading = PanelText(panel, "Title", "局域网 SMB2/SMB3 服务器发现（mDNS + 445 端口探测）", Style.headingSize, Style.ink);
            Box(heading.rectTransform, 28, 16, pw - 200, 48);

            var statusTxt = PanelText(panel, "Status", "正在扫描当前 Wi-Fi 局域网，请稍候（约 3–5 秒）…", Style.labelSize, Style.muted);
            Box(statusTxt.rectTransform, 28, 76, pw - 360, 44);

            var listRoot = Rect(panel, "DiscoveryList");
            Box(listRoot, 28, 134, pw - 56, 400);

            void StartScan()
            {
                CleanupSmbPopupState();
                Clear(listRoot);
                statusTxt.text = "正在扫描局域网 SMB 设备…";
                int seq = ++smbDiscoverySeq;
                smbDiscoveryCoroutine = StartCoroutine(SmbDiscoveryRoutine(seq, listRoot, statusTxt, pw - 56));
            }

            At(panel, "重新扫描", StartScan, pw - 320, 72, 136, 46, true);
            At(panel, "手动添加", () => OpenSmbEditorPopup(null), pw - 172, 72, 144, 46);
            At(panel, "返回", () => OpenSmbManagerPopup(0), 28, 550, 130, 50);

            StartScan();
        }

        IEnumerator SmbDiscoveryRoutine(int seq, RectTransform listRoot, TMP_Text statusTxt, float rowWidth)
        {
            List<SmbDiscoveredServer> found = null;
            string err = "";
            yield return Network.SmbClient.DiscoverLan(
                (list, e) => { found = list; err = e; },
                () => seq != smbDiscoverySeq || !listRoot);
            if (seq != smbDiscoverySeq || !listRoot || !statusTxt) yield break;
            smbDiscoveryCoroutine = null;

            if (!string.IsNullOrEmpty(err))
            {
                statusTxt.text = err;
                yield break;
            }
            if (found == null || found.Count == 0)
            {
                statusTxt.text = "未发现开启 445 端口的局域网 SMB 设备，可尝试手动添加主机名或局域网 IP（如 nas.local）。";
                yield break;
            }

            statusTxt.text = $"发现 {found.Count} 台局域网 SMB 设备，点击「配置连接」添加：";
            float y = 0f;
            for (int i = 0; i < found.Count && y + 58f <= 400f; i++)
            {
                var srv = found[i];
                var row = Rect(listRoot, "Disc_" + i);
                Box(row, 0, y, rowWidth, 56);
                RoundedSurface(row, new Color(1f, 1f, 1f, .09f), 12f, false);
                string tag = string.IsNullOrEmpty(srv.Tag) ? "" : $" · {srv.Tag}";
                string portStr = srv.Port == SmbRules.DefaultPort ? "" : $":{srv.Port}";
                var lbl = PanelText(row, "Lbl", $"{srv.Name}   （{srv.Host}{portStr}{tag}）", Style.labelSize, Style.ink);
                lbl.textWrappingMode = TextWrappingModes.NoWrap;
                lbl.overflowMode = SafeEllipsis(lbl.font);
                Box(lbl.rectTransform, 18, 0, rowWidth - 190, 56);
                At(row, "配置连接", () => OpenSmbEditorPopup(null, srv.Host, srv.Port, srv.Name), rowWidth - 156, 6, 144, 44, true);
                y += 64f;
            }
        }

        void OpenSmbEditorPopup(SmbServerEntry editing, string prefillHost = "", int prefillPort = SmbRules.DefaultPort, string prefillName = "")
        {
            string authMode = editing != null ? editing.AuthMode : SmbRules.AuthPassword;
            var panel = Popup(editing == null ? "添加 SMB 服务器" : $"编辑：{editing.Name}", 680f);
            float pw = Style.panel.x - 2 * Style.inset;
            var heading = PanelText(panel, "Title", editing == null ? "添加 SMB2/SMB3 服务器" : $"编辑：{editing.Name}", Style.headingSize, Style.ink);
            Box(heading.rectTransform, 28, 16, pw - 200, 48);

            string initAddr = editing != null
                ? SmbRules.FormatHostForAddress(editing.Host, editing.Port)
                : (string.IsNullOrEmpty(prefillHost) ? "" : SmbRules.FormatHostForAddress(prefillHost, prefillPort));

            var nameIn = CreatePopupField(panel, "名称", editing?.Name ?? prefillName ?? "", "如：群晖 NAS (nas1)", 78);
            var addrIn = CreatePopupField(panel, "地址", initAddr, "IP / 主机名 / smb://nas.local/video（禁止含密码）", 142);
            var shareIn = CreatePopupField(panel, "默认共享", editing?.DefaultShare ?? "", "选填（留空浏览全部共享，受限 NAS 可填如 video）", 206);
            var domainIn = CreatePopupField(panel, "域 / 工作组", editing?.Domain ?? "", "选填（通常留空）", 270);
            var userIn = CreatePopupField(panel, "用户名", editing?.Username ?? "", "访客模式可留空", 334);
            var passIn = CreatePopupField(panel, "密码", "", editing != null ? "留空保持原已加密密码" : "输入 SMB 登录密码", 398, secret: true);

            var modeLbl = PanelText(panel, "ModeLbl", "认证方式", Style.labelSize, Style.ink);
            Box(modeLbl.rectTransform, 28, 466, 220, 48);
            var modeButtons = new List<(string m, Button b)>();
            var modes = new[] { (SmbRules.AuthPassword, "账号密码"), (SmbRules.AuthGuest, "访客 / 匿名") };
            for (int i = 0; i < modes.Length; i++)
            {
                string m = modes[i].Item1;
                var b = At(panel, modes[i].Item2, () =>
                {
                    authMode = m;
                    foreach (var pair in modeButtons) SetPillSelected(pair.b, pair.m == authMode);
                }, 260 + i * 196, 466, 180, 48, m == authMode);
                modeButtons.Add((m, b));
            }

            var statusTxt = PanelText(panel, "Status", "", Style.labelSize, Style.muted);
            statusTxt.textWrappingMode = TextWrappingModes.NoWrap;
            statusTxt.overflowMode = SafeEllipsis(statusTxt.font);
            Box(statusTxt.rectTransform, 28, 526, pw - 56, 38);

            void Save(bool probeFirst)
            {
                if (!SmbRules.TryParseSmbInput(addrIn.text, out string host, out int port, out string parsedShare, out _, out string parseErr))
                {
                    statusTxt.text = parseErr;
                    return;
                }
                string share = !string.IsNullOrWhiteSpace(shareIn.text) ? shareIn.text.Trim() : parsedShare;
                var draft = new SmbServerEntry
                {
                    Id = editing?.Id ?? Guid.NewGuid().ToString("D"),
                    Name = nameIn.text,
                    Host = host,
                    Port = port,
                    DefaultShare = share,
                    AuthMode = authMode,
                    Domain = domainIn.text,
                    Username = userIn.text
                };
                string sec = passIn.text ?? "";
                bool preserve = editing != null && string.IsNullOrEmpty(sec);
                bool willReuseStoredSecret = preserve && SmbRules.ShouldPreserveSecret(
                    editing.Host, editing.Port, editing.AuthMode, editing.Domain, editing.Username,
                    draft.Host, draft.Port, draft.AuthMode, draft.Domain, draft.Username, sec);
                if (probeFirst && willReuseStoredSecret && Network.SmbServers.IsVaultLocked)
                {
                    statusTxt.text = "SMB 密钥库已锁定，请先在「管理 SMB」中重试解锁，或重新输入密码";
                    return;
                }
                string probeSec = willReuseStoredSecret ? editing.Password : sec;

                if (!probeFirst)
                {
                    string lanNote = SmbRules.IsPrivateLanHost(host) ? null : "已保存（提示：该地址非标准局域网段，请确认网络可达与安全）";
                    Commit(lanNote);
                    return;
                }

                statusTxt.text = SmbRules.IsPrivateLanHost(host)
                    ? "正在测试 SMB2/SMB3 连接…"
                    : "正在测试非标准局域网地址的 SMB2/SMB3 连接…";
                StartCoroutine(Network.SmbClient.Probe(draft, probeSec, (ok, msg) =>
                {
                    if (!statusTxt) return;
                    if (!ok)
                    {
                        statusTxt.text = "连接失败：" + msg;
                        return;
                    }
                    Commit(msg);
                }, () => !statusTxt));

                void Commit(string successNote = null)
                {
                    if (!Network.SmbServers.TrySave(draft, sec, preserve, out string saveErr))
                    {
                        statusTxt.text = saveErr;
                        return;
                    }
                    Network.SmbServers.SetActive(draft.Id);
                    Network.SmbClient.ClearTransientCaches();
                    DisposeSmbThumbnails();
                    smbNav.ShowRecent = false;
                    smbNav.Reset(draft.Id, draft.DefaultShare ?? "");
                    ClosePopup();
                    Feedback(string.IsNullOrEmpty(successNote) ? "已保存 SMB 服务器" : successNote);
                    Show();
                }
            }

            At(panel, "测试并保存", () => Save(true), 28, 580, 190, 52, true);
            At(panel, "直接保存", () => Save(false), 234, 580, 160, 52);
            At(panel, "返回", () => OpenSmbManagerPopup(0), 410, 580, 130, 52);
        }

        // --- SMB Thumbnail LRU Cache (bounded concurrency, zero main-thread I/O) ---

        void BindSmbThumbnail(RawImage target, CatalogMedia item)
        {
            if (!target || item == null) return;
            string key = item.Key;
            smbThumbTargets[target] = key;
            if (smbThumbCache.TryGetValue(key, out var cached) && cached)
            {
                TouchSmbThumbLru(key);
                target.texture = cached;
                target.gameObject.SetActive(true);
                return;
            }
            target.texture = null;
            target.gameObject.SetActive(false);
            if (!string.IsNullOrEmpty(item.Group) || smbThumbFailed.Contains(key)) return;
            if (!SmbRules.TryParseCatalogItemUri(item.Uri, out string serverId, out string share, out string relPath)) return;
            if (string.IsNullOrEmpty(relPath)) return;
            if (!smbThumbInFlight.Add(key)) return;

            bool isImage = !string.IsNullOrEmpty(item.SmbPosterPath);
            string thumbPath = isImage ? item.SmbPosterPath : relPath;
            smbThumbQueue.Enqueue((key, serverId, share, thumbPath, isImage));
            PumpSmbThumbQueue();
        }

        void UnbindSmbThumbnail(RawImage target)
        {
            if (!target) return;
            smbThumbTargets.Remove(target);
        }

        void PumpSmbThumbQueue()
        {
            while (smbThumbActiveLoads < MaxConcurrentSmbThumbs && smbThumbQueue.Count > 0)
            {
                var next = smbThumbQueue.Dequeue();
                if (!HasSmbThumbDemand(next.key))
                {
                    smbThumbInFlight.Remove(next.key);
                    continue;
                }
                smbThumbActiveLoads++;
                StartCoroutine(LoadSmbThumbnailRoutine(smbThumbGeneration, next.key, next.serverId, next.share, next.path, next.isImage));
            }
        }

        bool HasSmbThumbDemand(string key)
        {
            foreach (var kv in smbThumbTargets)
                if (kv.Key && kv.Value == key) return true;
            return false;
        }

        IEnumerator LoadSmbThumbnailRoutine(int gen, string key, string serverId, string share, string path, bool isImage)
        {
            Texture2D tex = null;
            bool wasCanceled = false;
            try
            {
                yield return Network.SmbClient.LoadThumbnail(
                    serverId, share, path, isImage, 360,
                    t => tex = t,
                    () =>
                    {
                        bool c = gen != smbThumbGeneration || !this || !HasSmbThumbDemand(key);
                        if (c) wasCanceled = true;
                        return c;
                    });
            }
            finally
            {
                if (gen == smbThumbGeneration)
                {
                    smbThumbActiveLoads = Math.Max(0, smbThumbActiveLoads - 1);
                    smbThumbInFlight.Remove(key);
                }
            }

            if (gen != smbThumbGeneration || !this)
            {
                if (tex) Destroy(tex);
                yield break;
            }

            if (!tex)
            {
                // Only cache real decode failures; scroll-away cancellations must stay retryable.
                if (!wasCanceled && HasSmbThumbDemand(key))
                    smbThumbFailed.Add(key);
                PumpSmbThumbQueue();
                yield break;
            }

            if (smbThumbCache.TryGetValue(key, out var old) && old)
                Destroy(old);
            smbThumbCache[key] = tex;
            TouchSmbThumbLru(key);
            EvictSmbThumbCache();

            foreach (var kv in smbThumbTargets)
            {
                if (kv.Key && kv.Value == key)
                {
                    kv.Key.texture = tex;
                    kv.Key.gameObject.SetActive(true);
                }
            }
            PumpSmbThumbQueue();
        }

        void TouchSmbThumbLru(string key)
        {
            smbThumbLru.Remove(key);
            smbThumbLru.AddLast(key);
        }

        void EvictSmbThumbCache()
        {
            while (smbThumbLru.Count > MaxSmbThumbCache)
            {
                string victim = smbThumbLru.First.Value;
                smbThumbLru.RemoveFirst();
                if (!smbThumbCache.TryGetValue(victim, out var tex)) continue;
                smbThumbCache.Remove(victim);
                foreach (var kv in smbThumbTargets)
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

        void DisposeSmbThumbnails()
        {
            smbThumbGeneration++;
            smbThumbQueue.Clear();
            smbThumbInFlight.Clear();
            smbThumbFailed.Clear();
            smbThumbTargets.Clear();
            smbThumbLru.Clear();
            smbThumbActiveLoads = 0;
            foreach (var kv in smbThumbCache)
                if (kv.Value) Destroy(kv.Value);
            smbThumbCache.Clear();
        }
    }
}
