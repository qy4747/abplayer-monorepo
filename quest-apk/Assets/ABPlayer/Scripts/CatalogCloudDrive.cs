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
        readonly CloudDriveBrowser cloudBrowser = new();
        IReadOnlyList<CatalogMedia> cloudDirectory;
        IReadOnlyList<CatalogMedia> CloudSiblings => !cloudShowRecent && State?.Loaded == true && cloudDirectory != null
            ? cloudDirectory : State?.Items;
        bool cloudShowRecent;
        Coroutine cloudQrCoroutine;
        Texture2D cloudQrTexture;

        public bool InCloudDrive => Source == RemoteMediaRules.CloudDriveSourceId && !InTasks;

        void CleanupCloudDrivePopupState()
        {
            if (cloudQrCoroutine != null) { StopCoroutine(cloudQrCoroutine); cloudQrCoroutine = null; }
            if (cloudQrTexture != null) { Destroy(cloudQrTexture); cloudQrTexture = null; }
        }

        void OnCloudDrivesChanged()
        {
            cloudDirectory = null;
            if (!ready) return;
            var key = RemoteMediaRules.CloudDriveSourceId + "/" + RemoteMediaRules.CloudDriveSourceId;
            if (states.TryGetValue(key, out var st)) st.Invalidate();
            if (InCloudDrive)
            {
                if (visible) Show();
                else rebuildOnReturn = true;
            }
        }

        void BuildCloudDriveToolbar(float y, float height, float reserve)
        {
            var store = Network.CloudDrives;
            var active = store.ActiveDrive;
            float left = Style.inset, right = Style.panel.x - Style.inset - reserve;
            At(header, "文件浏览", () => { if (cloudShowRecent) { cloudShowRecent = false; Reload(); } }, left, y, 128, height, !cloudShowRecent);
            At(header, "最近播放", () => { if (!cloudShowRecent) { cloudShowRecent = true; Reload(); } }, left + 140, y, 128, height, cloudShowRecent);
            left += 282;

            if (active != null && store.Drives.Count > 1)
            {
                var driveBtn = At(header, active.Name, OpenCloudDrivePicker, left, y, 190, height);
                if (Style.dropdownChevron) AddDropdownChevron(driveBtn, 190f);
                left += 202;
            }
            else if (active != null)
            {
                var tag = PanelText(header, "CloudName", active.Name, Style.labelSize, Style.ink);
                tag.textWrappingMode = TextWrappingModes.NoWrap;
                tag.overflowMode = SafeEllipsis(tag.font);
                Box(tag.rectTransform, left, y, 160, height);
                left += 170;
            }

            if (!cloudShowRecent && active != null && !cloudBrowser.IsRoot)
            {
                At(header, "上一级", BackCloudFolder, left, y, 100, height);
                left += 110;
                At(header, "根目录", () =>
                {
                    cloudBrowser.Reset(active.Id, active.Name, active.Kind == RemoteMediaRules.Kind115Open ? "0" : active.RootPath);
                    Reload();
                }, left, y, 100, height);
                left += 112;
            }

            At(header, "管理网盘", OpenCloudDriveManager, right - 130, y, 130, height, active == null);
            right -= 142;

            if (cloudShowRecent)
            {
                if (store.Recents.Count > 0)
                {
                    At(header, "清空记录", () => Confirm("清空网盘最近播放记录？（仅清理头显本地记录，不影响网盘原文件）", () =>
                    {
                        store.ClearRecents();
                        Reload();
                        Feedback("已清空网盘最近播放");
                    }), right - 126, y, 126, height);
                }
            }
            else if (active != null)
            {
                At(header, "刷新", () => { if (!State.Loading) { Network.CloudClient.ClearTransientCaches(); Reload(); } }, right - 92, y, 92, height);
                right -= 104;
                var folderImages = CloudImages();
                if (folderImages.Count > 0)
                {
                    string readLbl = $"漫画阅读({folderImages.Count}页)";
                    float readW = Mathf.Clamp(readLbl.Length * Style.labelSize * 0.85f + 30f, 140f, 198f);
                    At(header, readLbl, () => OpenCloudDriveComicImages(active, folderImages), right - readW, y, readW, height, true);
                    right -= readW + 12f;
                }
                bool hasPaging = cloudBrowser.HasPrevious || cloudBrowser.HasNext;
                if (cloudBrowser.HasNext)
                    At(header, "下一页", () => { if (!State.Loading && cloudBrowser.ChangePage(1)) Reload(); }, right - 100, y, 100, height);
                if (cloudBrowser.HasPrevious)
                    At(header, "上一页", () => { if (!State.Loading && cloudBrowser.ChangePage(-1)) Reload(); }, right - 290, y, 100, height);
                if (State.Loaded && hasPaging)
                {
                    var pg = PanelText(header, "CloudPage", $"第 {cloudBrowser.PageNumber} 页", Style.labelSize, Style.muted, true);
                    Box(pg.rectTransform, right - 190, y, 90, height);
                }
                string pathCaption = cloudBrowser.IsRoot ? "根目录" : cloudBrowser.Caption;
                var path = PanelText(header, "CloudPath", pathCaption, Style.headingSize, Style.ink);
                path.font = Style.cardTemplate.Title.font;
                path.textWrappingMode = TextWrappingModes.NoWrap;
                path.overflowMode = SafeEllipsis(path.font);
                float pagingReserve = hasPaging ? 304f : 12f;
                float pathW = Mathf.Max(120f, right - left - pagingReserve);
                Box(path.rectTransform, left, y - 4, pathW, height + 8);
            }

            float x = Style.gridInset + Style.cellInset, w = Style.panel.x - x * 2;
            bool canSort = !cloudShowRecent && active != null;
            bool webDav = active?.Kind == RemoteMediaRules.KindWebDav;
            if (canSort)
            {
                var sort = At(header, CloudSortLabel(cloudBrowser.Sort), () => OpenCloudSort(webDav),
                    x + w - 850, 102, 200, height);
                if (Style.dropdownChevron) AddDropdownChevron(sort, 200f);
            }
            string summary = cloudShowRecent
                ? $"共 {State.Items.Count} 条（仅记录头显本地播放的网盘视频）"
                : State.Loaded
                    ? cloudBrowser.Truncated
                        ? $"仅排序已读取的 {cloudBrowser.Total} 项 · 目录未读全" + (webDav ? "" : "，可切换服务分页")
                        : $"共 {cloudBrowser.Total} 项    ·    只读浏览"
                    : "只读浏览";
            if (CloudDriveGridMode)
            {
                CloudColumn("Name", summary, 0, w - (canSort ? 870 : 220));
            }
            else
            {
                CloudColumn("Name", "名称    ·    " + summary, 100, w - (canSort ? 970 : 760));
                CloudColumn("Type", "类型", w - 620, 168);
                CloudColumn("Size", "大小", w - 420, 186);
            }
            At(header, "封面", () => SetCloudDriveGridMode(true), x + w - 186, 102, 88, height, CloudDriveGridMode);
            At(header, "列表", () => SetCloudDriveGridMode(false), x + w - 90, 102, 88, height, !CloudDriveGridMode);

            void CloudColumn(string id, string text, float pos, float cw)
            {
                var label = PanelText(header, "CloudCol_" + id, text, Style.labelSize, Style.muted);
                label.textWrappingMode = TextWrappingModes.NoWrap;
                label.overflowMode = SafeEllipsis(label.font);
                Box(label.rectTransform, x + pos, 102, cw, height);
            }
        }

        static string CloudSortLabel(CloudSort sort) => sort switch
        {
            CloudSort.NameDescending => "名称降序",
            CloudSort.Newest => "修改新到旧",
            CloudSort.Oldest => "修改旧到新",
            CloudSort.Provider => "服务分页",
            _ => "名称升序"
        };

        void OpenCloudSort(bool webDav)
        {
            var options = new List<(string id, string label)>();
            foreach (CloudSort mode in Enum.GetValues(typeof(CloudSort)))
                if (!webDav || mode != CloudSort.Provider) options.Add((mode.ToString(), CloudSortLabel(mode)));
            Choose("网盘排序 · 缺少修改时间排最后", options.ToArray(), cloudBrowser.Sort.ToString(), id =>
            {
                ClosePopup();
                if (Enum.TryParse(id, out CloudSort mode) && cloudBrowser.ChangeSort(mode)) Reload();
            });
        }

        List<CatalogMedia> CloudImages()
        {
            var images = new List<CatalogMedia>();
            var siblings = CloudSiblings;
            if (siblings != null)
                foreach (var item in siblings)
                    if (item != null && item.Group != RemoteMediaRules.CloudDriveFolderGroup && LoungeRules.IsPicture(item.Title))
                        images.Add(item);
            return images;
        }

        string CloudDriveEmptyMessage()
        {
            var store = Network.CloudDrives;
            if (store.IsVaultLocked) return "系统密钥库暂时不可用，已锁定凭据保护\n请点击「管理网盘」重试解锁";
            if (cloudShowRecent) return "暂无网盘最近播放记录";
            if (store.Drives.Count == 0) return "尚未添加网盘连接\n请点击右上角「管理网盘」添加 WebDAV / OpenList / 115，或在桌面端 ABPlayer 一键同步";
            return cloudBrowser.IsRoot ? "该网盘根目录暂无可播放的视频、漫画或音乐" : "这个文件夹中没有可播放的视频、漫画或音乐";
        }

        IEnumerator BrowseCloudDrive(CatalogBrowseState state, string cursor, Action<CatalogPage> done)
        {
            var store = Network.CloudDrives;
            cloudDirectory = null;
            if (cloudShowRecent)
            {
                var rp = new CatalogPage();
                for (int i = 0; i < store.Recents.Count; i++)
                {
                    var r = store.Recents[i];
                    if (store.FindById(r.DriveId) == null) continue;
                    bool vr = RemoteMediaRules.TryDetectVrAndStereoFromFilename(r.Title, out string proj, out string layout);
                    rp.Items.Add(new CatalogMedia
                    {
                        Source = RemoteMediaRules.CloudDriveSourceId,
                        Uri = RemoteMediaRules.BuildCloudItemUri(r.DriveId, r.ItemId),
                        Value = r.ItemId,
                        Title = r.Title,
                        FileBytes = r.FileBytes,
                        Projection = proj,
                        Layout = layout,
                        Native = vr && (layout == "sbs" || layout == "tb")
                    });
                }
                done?.Invoke(rp);
                yield break;
            }
            var active = store.ActiveDrive;
            if (active == null)
            {
                done?.Invoke(new CatalogPage());
                yield break;
            }
            cloudBrowser.EnsureDrive(active.Id, active.Name, active.Kind == RemoteMediaRules.Kind115Open ? "0" : active.RootPath);
            int version = state.Version;
            CloudBrowseResult res = null;
            yield return Network.CloudClient.Browse(active, cloudBrowser.CurrentId, cloudBrowser.PageNumber, false, r => res = r,
                cloudBrowser.Sort, () => state.Version != version);
            if (state.Version != version) yield break;
            if (res == null || !string.IsNullOrEmpty(res.Error))
            {
                done?.Invoke(new CatalogPage { Message = res?.Error ?? "加载网盘目录失败" });
                yield break;
            }
            cloudDirectory = res.Directory;
            cloudBrowser.ApplyPageMeta(res.Page, res.Total, res.PageSize, res.HasNext, res.Truncated);
            var page = new CatalogPage();
            page.Items.AddRange(res.Items);
            done?.Invoke(page);
        }

        void OpenCloudDriveMedia(CatalogMedia media)
        {
            if (media == null) return;
            if (media.Group == RemoteMediaRules.CloudDriveFolderGroup)
            {
                if (!InCloudDrive) return;
                cloudBrowser.Enter(media.Value, media.Title, Offset);
                State.Invalidate();
                Show();
                return;
            }
            var activeDrive = Network.CloudDrives.ActiveDrive;
            var siblings = CloudSiblings;
            if (activeDrive != null && !cloudShowRecent)
            {
                if (LoungeRules.IsArchive(media.Title))
                {
                    OpenCloudDriveComicArchive(activeDrive, media, siblings);
                    return;
                }
                if (LoungeRules.IsPicture(media.Title))
                {
                    var imgs = CloudImages();
                    if (imgs.Count == 0) imgs.Add(media);
                    OpenCloudDriveComicImages(activeDrive, imgs, media);
                    return;
                }
                if (LoungeRules.IsMusic(media.Title))
                {
                    PlayCloudDriveAudio(activeDrive, media, siblings);
                    return;
                }
            }
            if (RemoteMediaRules.TryParseCloudItemUri(media.Uri, out string driveId, out string itemId))
                Network.CloudDrives.RecordRecent(driveId, itemId, media.Title, media.FileBytes);
            var playable = new List<CatalogMedia>();
            if (siblings != null)
            {
                for (int i = 0; i < siblings.Count; i++)
                {
                    var item = siblings[i];
                    if (item != null && item.Group != RemoteMediaRules.CloudDriveFolderGroup &&
                        RemoteMediaRules.IsVideoFilename(item.Title))
                        playable.Add(item);
                }
            }
            if (playable.Count == 0) playable.Add(media);
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(media, null, false, -1, playable);
        }

        void BackCloudFolder()
        {
            if (!InCloudDrive || cloudBrowser.IsRoot) return;
            State.Invalidate();
            State.Offset = cloudBrowser.Up();
            Show();
        }

        bool DismissCloudDriveOverlay()
        {
            if (visible && InCloudDrive && !cloudShowRecent && !cloudBrowser.IsRoot)
            {
                BackCloudFolder();
                return true;
            }
            return false;
        }

        void OpenCloudDrivePicker()
        {
            var store = Network.CloudDrives;
            var opts = new (string id, string label)[store.Drives.Count];
            for (int i = 0; i < store.Drives.Count; i++)
                opts[i] = (store.Drives[i].Id, store.Drives[i].Name);
            Choose("选择网盘", opts, store.ActiveDriveId, id =>
            {
                ClosePopup();
                cloudShowRecent = false;
                store.SetActive(id);
                var d = store.FindById(id);
                if (d != null) cloudBrowser.Reset(d.Id, d.Name, d.Kind == RemoteMediaRules.Kind115Open ? "0" : d.RootPath);
                Reload();
            });
        }

        void OpenCloudDriveManager()
        {
            var store = Network.CloudDrives;
            float panelH = Mathf.Clamp(250f + store.Drives.Count * 66f + (store.IsVaultLocked ? 72f : 0f), 320f, 760f);
            var panel = Popup("管理网盘", panelH);
            float pw = Style.panel.x - 2 * Style.inset;
            var title = PanelText(panel, "Title", "管理网盘连接（仅只读浏览，凭据加密存储在头显）", Style.headingSize, Style.ink);
            Box(title.rectTransform, 28, 16, pw - 200, 48);

            float y = 78f;
            if (store.IsVaultLocked)
            {
                var warn = PanelText(panel, "Warn", "密钥库暂时不可用，已锁定写入以防清空既有凭据", Style.labelSize, new Color(1f, .78f, .35f));
                Box(warn.rectTransform, 28, y, pw - 420, 48);
                At(panel, "重试解锁", () => { store.TryRetryUnlockVault(); OpenCloudDriveManager(); }, pw - 380, y, 160, 48, true);
                At(panel, "重置凭据", () => Confirm("确认清空并重置所有网盘加密凭据？此操作不可撤销。", () => { store.ForceResetVault(); OpenCloudDriveManager(); }), pw - 206, y, 160, 48);
                y += 66f;
            }

            At(panel, "+ 添加 WebDAV", () => OpenCloudDriveEditor(RemoteMediaRules.KindWebDav, null), 28, y, 200, 50, true);
            At(panel, "+ 添加 OpenList", () => OpenCloudDriveEditor(RemoteMediaRules.KindOpenList, null), 242, y, 210, 50, true);
            At(panel, "+ 115 扫码登录", () => Open115QrPopup(null), 466, y, 210, 50, true);
            y += 68f;

            int shown = 0;
            for (int i = 0; i < store.Drives.Count && y + 58f < panelH - 16f; i++)
            {
                var d = store.Drives[i];
                bool isActive = d.Id == store.ActiveDriveId;
                string badge = d.Kind == RemoteMediaRules.Kind115Open
                    ? (string.IsNullOrEmpty(d.Secret) ? "115 · 未登录" : "115 · 已授权")
                    : $"{d.Kind} · {d.BaseUrl}";
                var rowBg = Rect(panel, "Row_" + i);
                Box(rowBg, 28, y, pw - 56, 56);
                RoundedSurface(rowBg, isActive ? new Color(1f, 1f, 1f, .16f) : new Color(1f, 1f, 1f, .07f), 12f, false);
                var lbl = PanelText(rowBg, "Lbl", $"{d.Name}   （{badge}）", Style.labelSize, Style.ink);
                lbl.textWrappingMode = TextWrappingModes.NoWrap;
                lbl.overflowMode = SafeEllipsis(lbl.font);
                Box(lbl.rectTransform, 18, 0, pw - 490, 56);
                At(rowBg, isActive ? "当前" : "切换", () =>
                {
                    ClosePopup();
                    cloudShowRecent = false;
                    store.SetActive(d.Id);
                    cloudBrowser.Reset(d.Id, d.Name, d.Kind == RemoteMediaRules.Kind115Open ? "0" : d.RootPath);
                    Reload();
                }, pw - 456, 6, 110, 44, isActive);
                if (d.Kind == RemoteMediaRules.Kind115Open)
                    At(rowBg, "扫码", () => Open115QrPopup(d), pw - 334, 6, 110, 44);
                else
                    At(rowBg, "编辑", () => OpenCloudDriveEditor(d.Kind, d), pw - 334, 6, 110, 44);
                At(rowBg, "删除", () => Confirm($"删除网盘连接「{d.Name}」？仅移除本地配置与凭据，不影响网盘文件。", () =>
                {
                    if (store.TryRemove(d.Id, out string err)) OpenCloudDriveManager();
                    else Feedback(err);
                }), pw - 212, 6, 110, 44);
                y += 64f;
                shown++;
            }
            if (store.Drives.Count == 0)
            {
                var empty = PanelText(panel, "Empty", "暂无网盘连接。点击上方按钮添加，或在电脑端 ABPlayer 设置 → 网盘与 Emby 中一键同步。", Style.labelSize, Style.muted);
                Box(empty.rectTransform, 28, y + 12, pw - 56, 48);
            }
            else if (shown < store.Drives.Count)
            {
                var more = PanelText(panel, "More", $"仅展示前 {shown} 项（共 {store.Drives.Count} 项），完整列表可在桌面端管理。", Style.labelSize, Style.muted);
                Box(more.rectTransform, 28, panelH - 52, pw - 56, 40);
            }
        }

        TMP_InputField CreatePopupField(RectTransform parent, string labelText, string initial, string placeholder, float y, bool secret = false)
        {
            var lbl = PanelText(parent, "L_" + labelText, labelText, Style.labelSize, Style.ink);
            Box(lbl.rectTransform, 28, y, 220, 50);
            var input = Input(parent, initial ?? "", placeholder, Style, null);
            foreach (var btn in input.GetComponentsInChildren<Button>(true)) btn.gameObject.SetActive(false);
            float pw = Style.panel.x - 2 * Style.inset;
            Box((RectTransform)input.transform, 260, y, pw - 310, 52);
            input.contentType = secret ? TMP_InputField.ContentType.Password : TMP_InputField.ContentType.Standard;
            input.lineType = TMP_InputField.LineType.SingleLine;
            input.richText = false;
            if (input.textComponent) input.textComponent.richText = false;
            input.SetTextWithoutNotify(initial ?? "");
            return input;
        }

        void OpenCloudDriveEditor(string kind, CloudDriveEntry editing)
        {
            bool isWebDav = kind == RemoteMediaRules.KindWebDav;
            string authMode = editing != null ? editing.AuthMode : (isWebDav ? RemoteMediaRules.AuthBasic : RemoteMediaRules.AuthPassword);
            var panel = Popup(editing == null ? $"添加 {kind}" : $"编辑 {editing.Name}", 600f);
            float pw = Style.panel.x - 2 * Style.inset;
            var heading = PanelText(panel, "Title", editing == null ? (isWebDav ? "添加 WebDAV 连接" : "添加 OpenList / AList") : $"编辑：{editing.Name}", Style.headingSize, Style.ink);
            Box(heading.rectTransform, 28, 16, pw - 200, 48);

            var nameIn = CreatePopupField(panel, "名称", editing?.Name ?? "", isWebDav ? "如：家庭 NAS" : "如：OpenList", 84);
            var urlIn = CreatePopupField(panel, "地址", editing?.BaseUrl ?? "", isWebDav ? "http(s)://主机:端口/dav" : "http(s)://主机:5244", 150);
            var rootIn = CreatePopupField(panel, "初始路径", editing?.RootPath ?? "/", "/", 216);
            var userIn = CreatePopupField(panel, "用户名", editing?.Username ?? "", "匿名或 Token 模式可留空", 282);
            var secretIn = CreatePopupField(panel, authMode == RemoteMediaRules.AuthToken ? "令牌" : "密码", "", editing != null ? "留空保持原凭据" : "输入密码或令牌", 348, secret: true);

            var modeLbl = PanelText(panel, "ModeLbl", "鉴权方式", Style.labelSize, Style.ink);
            Box(modeLbl.rectTransform, 28, 418, 220, 48);
            string[] modes = isWebDav
                ? new[] { RemoteMediaRules.AuthBasic, RemoteMediaRules.AuthNone }
                : new[] { RemoteMediaRules.AuthPassword, RemoteMediaRules.AuthToken, RemoteMediaRules.AuthNone };
            var modeButtons = new List<(string m, Button b)>();
            for (int i = 0; i < modes.Length; i++)
            {
                string m = modes[i];
                var b = At(panel, m, () =>
                {
                    authMode = m;
                    foreach (var pair in modeButtons) SetPillSelected(pair.b, pair.m == authMode);
                }, 260 + i * 168, 418, 152, 48, m == authMode);
                modeButtons.Add((m, b));
            }

            var statusTxt = PanelText(panel, "Status", "", Style.labelSize, Style.muted);
            Box(statusTxt.rectTransform, 28, 476, pw - 56, 36);

            void Save(bool probeFirst)
            {
                var draft = new CloudDriveEntry
                {
                    Id = editing?.Id ?? Guid.NewGuid().ToString("D"),
                    Kind = kind,
                    Name = nameIn.text,
                    BaseUrl = urlIn.text,
                    RootPath = rootIn.text,
                    Username = userIn.text,
                    AuthMode = authMode
                };
                string sec = secretIn.text ?? "";
                bool preserve = editing != null && string.IsNullOrEmpty(sec);
                string probeSec = preserve && RemoteMediaRules.ShouldPreserveSecret(editing.Kind, editing.BaseUrl, editing.AuthMode,
                    draft.Kind, draft.BaseUrl, draft.AuthMode, sec) ? editing.Secret : sec;

                if (!probeFirst)
                {
                    Commit();
                    return;
                }
                statusTxt.text = "正在测试连接…";
                StartCoroutine(Network.CloudClient.Probe(draft, probeSec, (ok, msg) =>
                {
                    if (!statusTxt) return;
                    if (!ok) { statusTxt.text = "连接失败：" + msg; return; }
                    Commit();
                }));

                void Commit()
                {
                    if (!Network.CloudDrives.TrySave(draft, sec, preserve, out string err))
                    {
                        statusTxt.text = err;
                        return;
                    }
                    Network.CloudDrives.SetActive(draft.Id);
                    cloudShowRecent = false;
                    cloudBrowser.Reset(draft.Id, draft.Name, draft.RootPath);
                    ClosePopup();
                    Feedback("已保存网盘连接");
                    Show();
                }
            }

            At(panel, "测试并保存", () => Save(true), 28, 524, 180, 52, true);
            At(panel, "直接保存", () => Save(false), 224, 524, 150, 52);
            At(panel, "返回", OpenCloudDriveManager, 390, 524, 120, 52);
        }

        void Open115QrPopup(CloudDriveEntry editing)
        {
            var panel = Popup("115 网盘扫码登录", 540f);
            float pw = Style.panel.x - 2 * Style.inset;
            var heading = PanelText(panel, "Title", "115 官方开放平台 OAuth2 PKCE 扫码登录", Style.headingSize, Style.ink);
            Box(heading.rectTransform, 28, 16, pw - 200, 48);

            string defaultCid = editing != null && !string.IsNullOrEmpty(editing.ClientId)
                ? editing.ClientId
                : CloudDriveStore.GetDefault115ClientId();
            var cidIn = CreatePopupField(panel, "client_id", defaultCid, "选填；未内置时请填写自有 115 开放平台 client_id", 82);

            var qrBox = Rect(panel, "QrBox");
            Box(qrBox, 48, 160, 260, 260);
            RoundedSurface(qrBox, Color.white, 14, false);
            var qrImg = Rect(qrBox, "QrImg").gameObject.AddComponent<RawImage>();
            Box(qrImg.rectTransform, 10, 10, 240, 240);
            qrImg.raycastTarget = false;

            var statusTxt = PanelText(panel, "Status", string.IsNullOrEmpty(defaultCid)
                ? "当前未内置 115 client_id。请填写自有 client_id 后点击「获取二维码」；若暂未申请，可通过 OpenList / CloudDrive2 WebDAV 挂载 115。"
                : "正在请求 115 授权二维码…", Style.labelSize, Style.ink);
            statusTxt.textWrappingMode = TextWrappingModes.Normal;
            Box(statusTxt.rectTransform, 344, 176, pw - 392, 160);

            void StartQr()
            {
                CleanupCloudDrivePopupState();
                cloudQrCoroutine = StartCoroutine(Cloud115QrRoutine(editing, cidIn.text, qrImg, statusTxt));
            }

            At(panel, "获取 / 刷新二维码", StartQr, 344, 360, 230, 50, true);
            At(panel, "返回", OpenCloudDriveManager, 590, 360, 120, 50);

            if (!string.IsNullOrEmpty(defaultCid)) StartQr();
        }

        IEnumerator Cloud115QrRoutine(CloudDriveEntry editing, string clientId, RawImage qrImg, TMP_Text statusTxt)
        {
            statusTxt.text = "正在请求 115 授权二维码…";
            Cloud115QrSession session = null;
            string startErr = "";
            yield return Network.CloudClient.Start115QrLogin(clientId, (s, e) => { session = s; startErr = e; });
            if (!qrImg || !statusTxt) yield break;
            if (session == null)
            {
                statusTxt.text = startErr;
                yield break;
            }
            if (!CloudDriveRules.FitsQrCodeLimit(session.QrCode))
            {
                statusTxt.text = $"二维码内容长度超过当前渲染器上限（{CloudDriveRules.Open115MaxQrBytes} 字节），请改用 OpenList / WebDAV 挂载 115。";
                yield break;
            }
            if (cloudQrTexture != null) { Destroy(cloudQrTexture); cloudQrTexture = null; }
            cloudQrTexture = BilibiliLoginCode.Render(session.QrCode);
            if (cloudQrTexture == null)
            {
                statusTxt.text = "生成二维码失败，请刷新重试";
                yield break;
            }
            qrImg.texture = cloudQrTexture;
            statusTxt.text = "请使用手机 115 App 扫码并确认授权…";

            while (qrImg && statusTxt)
            {
                string st = "waiting";
                string msg = "";
                yield return Network.CloudClient.Poll115QrLogin(session, (s, m) => { st = s; msg = m; });
                if (!qrImg || !statusTxt) yield break;
                if (st == "scanned") statusTxt.text = msg;
                else if (st == "expired" || st == "canceled")
                {
                    statusTxt.text = msg + "，请点击「获取 / 刷新二维码」";
                    yield break;
                }
                else if (st == "confirmed")
                {
                    statusTxt.text = "已确认，正在换取访问令牌…";
                    string secretJson = "";
                    string exErr = "";
                    yield return Network.CloudClient.Exchange115DeviceCode(session, (s, e) => { secretJson = s; exErr = e; });
                    if (!qrImg || !statusTxt) yield break;
                    if (string.IsNullOrEmpty(secretJson))
                    {
                        statusTxt.text = exErr;
                        yield break;
                    }
                    var entry = editing != null ? editing.CloneMeta() : new CloudDriveEntry
                    {
                        Id = Guid.NewGuid().ToString("D"),
                        Kind = RemoteMediaRules.Kind115Open,
                        Name = "115 网盘",
                        BaseUrl = CloudDriveRules.Open115ApiBase,
                        AuthMode = RemoteMediaRules.AuthPkce,
                        RootPath = "0"
                    };
                    entry.ClientId = (clientId ?? "").Trim();
                    if (!Network.CloudDrives.TrySave(entry, secretJson, preserveExistingSecret: false, out string saveErr))
                    {
                        statusTxt.text = saveErr;
                        yield break;
                    }
                    Network.CloudDrives.SetActive(entry.Id);
                    cloudShowRecent = false;
                    cloudBrowser.Reset(entry.Id, entry.Name, "0");
                    ClosePopup();
                    Feedback("115 网盘授权成功");
                    Show();
                    yield break;
                }
                yield return new WaitForSecondsRealtime(1.5f);
            }
        }
    }
}
