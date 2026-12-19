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
        readonly List<EmbyLibraryView> embyViews = new();
        string embyViewsServerId = "";
        string embyActiveViewId = "__resume";
        string embySearch = "";
        bool embyViewsLoaded;
        Coroutine embyDetailCoroutine;
        int embyDetailVersion;
        int embyEpPage;
        int embySelectedSeasonIdx;
        int embySelectedSourceIdx;
        bool embyForceTranscode;

        public bool InEmby => Source == RemoteMediaRules.EmbySourceId && !InTasks;
        bool IsEmbyPortraitGrid => InEmby && IsCurrentEmbyViewPortrait();

        bool IsCurrentEmbyViewPortrait()
        {
            if (embyActiveViewId == "__resume") return false;
            if (!string.IsNullOrEmpty(embySearch)) return true;
            for (int i = 0; i < embyViews.Count; i++)
                if (embyViews[i].Id == embyActiveViewId)
                    return EmbyRules.IsPortraitCollectionType(embyViews[i].CollectionType);
            return true;
        }

        void CleanupEmbyPopupState()
        {
            embyDetailVersion++;
            if (embyDetailCoroutine != null) { StopCoroutine(embyDetailCoroutine); embyDetailCoroutine = null; }
        }

        void OnEmbyServersChanged()
        {
            if (!ready) return;
            embyViewsLoaded = false;
            embyViewsServerId = "";
            var key = RemoteMediaRules.EmbySourceId + "/" + RemoteMediaRules.EmbySourceId;
            if (states.TryGetValue(key, out var st)) st.Invalidate();
            if (InEmby)
            {
                if (visible) Show();
                else rebuildOnReturn = true;
            }
        }

        void BuildEmbyToolbar(float y, float height, float reserve)
        {
            var store = Network.EmbyServers;
            var active = store.ActiveServer;
            float left = Style.inset, right = Style.panel.x - Style.inset - reserve;

            if (active != null && store.Servers.Count > 1)
            {
                var srvBtn = At(header, active.Name, OpenEmbyServerPicker, left, y, 180, height);
                if (Style.dropdownChevron) AddDropdownChevron(srvBtn, 180f);
                left += 192;
            }
            else if (active != null)
            {
                var lbl = PanelText(header, "EmbySrv", active.Name, Style.headingSize, Style.ink);
                lbl.textWrappingMode = TextWrappingModes.NoWrap;
                lbl.overflowMode = SafeEllipsis(lbl.font);
                Box(lbl.rectTransform, left, y, 170, height);
                left += 180;
            }

            At(header, "管理服务器", OpenEmbyManager, right - 148, y, 148, height, active == null);
            right -= 160;
            if (active != null)
            {
                At(header, "刷新", () => { if (!State.Loading) { embyViewsLoaded = false; Reload(); } }, right - 92, y, 92, height);
                right -= 104;
                if (!string.IsNullOrEmpty(embySearch))
                {
                    At(header, "清除搜索", () => { embySearch = ""; Reload(); }, right - 120, y, 120, height);
                    right -= 132;
                }
                At(header, string.IsNullOrEmpty(embySearch) ? "搜索" : $"搜：{embySearch}", OpenEmbySearchPopup, right - 140, y, 140, height, !string.IsNullOrEmpty(embySearch));
                right -= 152;
            }

            // Second row: library views
            float row2Y = 96f;
            float vx = Style.inset;
            if (active != null && embyViews.Count > 0)
            {
                for (int i = 0; i < embyViews.Count; i++)
                {
                    var v = embyViews[i];
                    float bw = Mathf.Clamp(44f + v.Name.Length * 20f, 108f, 210f);
                    if (vx + bw > Style.panel.x - Style.inset - 120f)
                    {
                        var moreBtn = At(header, "更多", OpenEmbyViewPicker, vx, row2Y, 110, height);
                        if (Style.dropdownChevron) AddDropdownChevron(moreBtn, 110f);
                        break;
                    }
                    string vid = v.Id;
                    At(header, v.Name, () =>
                    {
                        embyActiveViewId = vid;
                        embySearch = "";
                        ConfigureBrowserCells();
                        Reload();
                    }, vx, row2Y, bw, height, embyActiveViewId == vid && string.IsNullOrEmpty(embySearch));
                    vx += bw + 10f;
                }
            }
            else if (active != null)
            {
                var hint = PanelText(header, "EmbyHint", "正在加载媒体库分类…", Style.labelSize, Style.muted);
                Box(hint.rectTransform, vx, row2Y, 400, height);
            }
        }

        string EmbyEmptyMessage()
        {
            var store = Network.EmbyServers;
            if (store.IsVaultLocked) return "系统密钥库暂时不可用，已锁定凭据保护\n请点击「管理服务器」重试解锁";
            if (store.Servers.Count == 0) return "尚未添加 Emby / Jellyfin 服务器\n请点击右上角「管理服务器」添加，或在桌面端 ABPlayer 一键同步";
            if (!string.IsNullOrEmpty(embySearch)) return $"未找到与「{embySearch}」匹配的影片";
            return embyActiveViewId == "__resume" ? "暂无继续观看记录" : "该媒体库暂无内容";
        }

        IEnumerator BrowseEmby(CatalogBrowseState state, string cursor, Action<CatalogPage> done)
        {
            var active = Network.EmbyServers.ActiveServer;
            if (active == null) { done?.Invoke(new CatalogPage()); yield break; }

            if (!embyViewsLoaded || embyViewsServerId != active.Id)
            {
                List<EmbyLibraryView> views = null;
                string vErr = "";
                yield return Network.EmbyClient.FetchViews(active, (list, e) => { views = list; vErr = e; });
                if (!string.IsNullOrEmpty(vErr))
                {
                    done?.Invoke(new CatalogPage { Message = vErr });
                    yield break;
                }
                embyViews.Clear();
                if (views != null) embyViews.AddRange(views);
                embyViewsServerId = active.Id;
                embyViewsLoaded = true;
                bool hasActive = false;
                for (int i = 0; i < embyViews.Count; i++)
                    if (embyViews[i].Id == embyActiveViewId) { hasActive = true; break; }
                if (!hasActive) embyActiveViewId = embyViews.Count > 0 ? embyViews[0].Id : "__resume";
            }

            CatalogPage page = null;
            yield return Network.EmbyClient.BrowseView(active, embyActiveViewId, embySearch, cursor, IsCurrentEmbyViewPortrait(), p => page = p);
            done?.Invoke(page ?? new CatalogPage { Message = "加载 Emby 媒体库失败" });
        }

        void OpenEmbyMedia(CatalogMedia media)
        {
            if (media == null) return;
            var active = Network.EmbyServers.ActiveServer;
            if (active == null || !RemoteMediaRules.TryParseEmbyItemUri(media.Uri, out string serverId, out string itemId)) return;
            var srv = Network.EmbyServers.FindById(serverId) ?? active;
            string type = Network.EmbyClient.GetItemType(media.Uri);
            if (type == "Episode" && embyActiveViewId == "__resume")
            {
                CleanupEmbyPopupState();
                int ver = embyDetailVersion;
                embyDetailCoroutine = StartCoroutine(OpenEmbyResumeEpisodeRoutine(srv, media, itemId, ver));
                return;
            }
            OpenEmbyDetailPopup(srv, itemId, media.Title);
        }

        IEnumerator OpenEmbyResumeEpisodeRoutine(EmbyServerEntry server, CatalogMedia media, string itemId, int ver)
        {
            string seriesId = "";
            string seasonId = "";
            string seriesName = "";
            if (!Network.EmbyClient.TryGetEpisodeSeriesInfo(media.Uri, out seriesId, out seasonId, out seriesName))
            {
                EmbyItemDetail detail = null;
                yield return Network.EmbyClient.FetchItemDetail(server, itemId, (d, _) => detail = d);
                if (!visible || !InEmby || ver != embyDetailVersion) yield break;
                if (detail != null && detail.Type == "Episode")
                {
                    seriesId = detail.SeriesId;
                    seasonId = detail.SeasonId;
                    seriesName = detail.SeriesName;
                }
            }
            if (!string.IsNullOrEmpty(seriesId))
            {
                List<EmbyEpisodeInfo> episodes = null;
                yield return Network.EmbyClient.FetchEpisodes(server, seriesId, seasonId, (list, _) => episodes = list);
                if (!visible || !InEmby || ver != embyDetailVersion) yield break;
                if (episodes != null && episodes.Count > 1)
                {
                    int idx = episodes.FindIndex(ep => string.Equals(ep.Id, itemId, StringComparison.Ordinal));
                    if (idx >= 0)
                    {
                        if (episodes[idx].ResumeSeconds <= 0.5 && media.ResumeSeconds > 0.5)
                            episodes[idx].ResumeSeconds = media.ResumeSeconds;
                        embyForceTranscode = false;
                        var seriesStub = new EmbyItemDetail
                        {
                            ServerId = server.Id,
                            Id = seriesId,
                            Name = string.IsNullOrEmpty(seriesName) ? media.Title : seriesName,
                            CoverUrl = media.Cover
                        };
                        embyDetailCoroutine = null;
                        PlayEmbyEpisode(server, seriesStub, episodes, idx);
                        yield break;
                    }
                }
            }
            if (!visible || !InEmby || ver != embyDetailVersion) yield break;
            embyDetailCoroutine = null;
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(media, null, false, -1, new List<CatalogMedia> { media });
        }

        bool DismissEmbyOverlay()
        {
            if (visible && InEmby && !string.IsNullOrEmpty(embySearch))
            {
                embySearch = "";
                Reload();
                return true;
            }
            return false;
        }

        void OpenEmbySearchPopup()
        {
            var panel = Popup("搜索 Emby 媒体库", 260f);
            float pw = Style.panel.x - 2 * Style.inset;
            var heading = PanelText(panel, "Title", "搜索影片或剧集", Style.headingSize, Style.ink);
            Box(heading.rectTransform, 28, 16, pw - 200, 48);
            var qIn = CreatePopupField(panel, "关键词", embySearch, "输入片名、剧名关键词", 92);
            void Submit()
            {
                embySearch = (qIn.text ?? "").Trim();
                ClosePopup();
                ConfigureBrowserCells();
                Reload();
            }
            qIn.onSubmit.AddListener(_ => Submit());
            At(panel, "搜索", Submit, 28, 174, 160, 52, true);
        }

        void OpenEmbyServerPicker()
        {
            var store = Network.EmbyServers;
            var opts = new (string id, string label)[store.Servers.Count];
            for (int i = 0; i < store.Servers.Count; i++) opts[i] = (store.Servers[i].Id, store.Servers[i].Name);
            Choose("选择 Emby 服务器", opts, store.ActiveServerId, id =>
            {
                ClosePopup();
                embyViewsLoaded = false;
                embySearch = "";
                store.SetActive(id);
                Reload();
            });
        }

        void OpenEmbyViewPicker()
        {
            var opts = new (string id, string label)[embyViews.Count];
            for (int i = 0; i < embyViews.Count; i++) opts[i] = (embyViews[i].Id, embyViews[i].Name);
            Choose("选择媒体库", opts, embyActiveViewId, id =>
            {
                ClosePopup();
                embyActiveViewId = id;
                embySearch = "";
                ConfigureBrowserCells();
                Reload();
            });
        }

        void OpenEmbyDetailPopup(EmbyServerEntry server, string itemId, string fallbackTitle)
        {
            embySelectedSeasonIdx = 0;
            embySelectedSourceIdx = 0;
            embyEpPage = 0;
            embyForceTranscode = false;
            var panel = Popup(fallbackTitle ?? "影片详情", 680f);
            // Popup closes any prior popup and bumps embyDetailVersion; capture after Popup().
            int ver = embyDetailVersion;
            float pw = Style.panel.x - 2 * Style.inset;
            var title = PanelText(panel, "Title", fallbackTitle ?? "正在加载详情…", Style.headingSize, Style.ink);
            Box(title.rectTransform, 28, 16, pw - 200, 48);
            var loading = PanelText(panel, "Loading", "正在从服务器获取详情…", Style.labelSize, Style.muted);
            Box(loading.rectTransform, 28, 110, pw - 56, 48);

            embyDetailCoroutine = StartCoroutine(LoadEmbyDetailRoutine(server, itemId, ver));
        }

        IEnumerator LoadEmbyDetailRoutine(EmbyServerEntry server, string itemId, int ver)
        {
            EmbyItemDetail detail = null;
            string err = "";
            yield return Network.EmbyClient.FetchItemDetail(server, itemId, (d, e) => { detail = d; err = e; });
            if (!popover || ver != embyDetailVersion) yield break;
            if (detail == null)
            {
                Feedback(string.IsNullOrEmpty(err) ? "加载详情失败" : err);
                ClosePopup();
                yield break;
            }
            List<EmbyEpisodeInfo> episodes = null;
            if (detail.Type == "Series")
            {
                string seasonId = "";
                if (detail.Seasons.Count > 0)
                {
                    var seasonNums = new int[detail.Seasons.Count];
                    for (int i = 0; i < detail.Seasons.Count; i++) seasonNums[i] = detail.Seasons[i].IndexNumber;
                    embySelectedSeasonIdx = EmbyRules.PickDefaultSeasonIndex(seasonNums);
                    seasonId = detail.Seasons[embySelectedSeasonIdx].Id;
                }
                yield return Network.EmbyClient.FetchEpisodes(server, detail.Id, seasonId, (list, e) => episodes = list);
            }
            else if (detail.Type == "Episode" && !string.IsNullOrEmpty(detail.SeriesId))
            {
                yield return Network.EmbyClient.FetchEpisodes(server, detail.SeriesId, detail.SeasonId, (list, e) => episodes = list);
            }
            if (!popover || ver != embyDetailVersion) yield break;
            RenderEmbyDetailPopup(server, detail, episodes);
        }

        void RenderEmbyDetailPopup(EmbyServerEntry server, EmbyItemDetail detail, List<EmbyEpisodeInfo> episodes)
        {
            var panel = Popup(detail.Name, 740f);
            float pw = Style.panel.x - 2 * Style.inset;
            var title = PanelText(panel, "Title", detail.Name, Style.headingSize, Style.ink);
            title.font = Style.cardTemplate.Title.font;
            Box(title.rectTransform, 28, 16, pw - 200, 48);

            string metaLine = $"{server.Name}";
            if (detail.Year > 0) metaLine += $"   ·   {detail.Year}";
            if (detail.Rating > 0) metaLine += $"   ·   评分 {detail.Rating:0.0}";
            if (detail.DurationSeconds > 0) metaLine += $"   ·   {Mathf.RoundToInt((float)detail.DurationSeconds / 60f)} 分钟";
            var meta = PanelText(panel, "Meta", metaLine, Style.labelSize, Style.muted);
            Box(meta.rectTransform, 28, 70, pw - 56, 36);

            var overview = PanelText(panel, "Overview", string.IsNullOrWhiteSpace(detail.Overview) ? "暂无简介" : detail.Overview, Style.labelSize, Style.ink);
            overview.textWrappingMode = TextWrappingModes.Normal;
            Box(overview.rectTransform, 28, 112, pw - 56, 120);

            float y = 248f;
            if (detail.Type != "Series")
            {
                if (detail.Sources.Count > 1)
                {
                    var sLbl = PanelText(panel, "SrcLbl", "版本", Style.labelSize, Style.muted);
                    Box(sLbl.rectTransform, 28, y, 90, 46);
                    float sx = 124f;
                    for (int i = 0; i < detail.Sources.Count && sx + 180f < pw - 28f; i++)
                    {
                        int idx = i;
                        string sn = detail.Sources[i].Name;
                        if (sn.Length > 18) sn = sn.Substring(0, 18) + "…";
                        At(panel, sn, () => { embySelectedSourceIdx = idx; RenderEmbyDetailPopup(server, detail, episodes); }, sx, y, 220, 46, embySelectedSourceIdx == idx);
                        sx += 232f;
                    }
                    y += 60f;
                }
                At(panel, embyForceTranscode ? "强制兼容转码：开" : "强制兼容转码：关", () =>
                {
                    embyForceTranscode = !embyForceTranscode;
                    RenderEmbyDetailPopup(server, detail, episodes);
                }, 28, y, 260, 48, embyForceTranscode);
                y += 68f;

                string playLabel = detail.ResumeSeconds > 10 ? $"继续播放（{FormatDuration(detail.ResumeSeconds)}）" : "立即播放";
                At(panel, playLabel, () => PlayEmbyDetailItem(server, detail, fromStart: false, episodes: episodes), 28, y, 260, 56, true);
                if (detail.ResumeSeconds > 10)
                    At(panel, "从头播放", () => PlayEmbyDetailItem(server, detail, fromStart: true, episodes: episodes), 304, y, 160, 56);
                return;
            }

            // Series: seasons + paginated episodes
            if (detail.Seasons.Count > 0)
            {
                float sx = 28f;
                int shownSeasons = 0;
                for (int i = 0; i < detail.Seasons.Count; i++)
                {
                    bool hasMoreAfter = i + 1 < detail.Seasons.Count;
                    float limitX = hasMoreAfter ? pw - 166f : pw - 28f;
                    if (sx + 150f > limitX && shownSeasons > 0)
                    {
                        var moreSeaBtn = At(panel, $"更多季 ({detail.Seasons.Count})", () => OpenEmbySeasonPicker(server, detail), sx, y, 148, 46, embySelectedSeasonIdx >= shownSeasons);
                        if (Style.dropdownChevron) AddDropdownChevron(moreSeaBtn, 148f);
                        break;
                    }
                    int idx = i;
                    string sName = detail.Seasons[i].Name;
                    if (sName.Length > 7) sName = sName.Substring(0, 7) + "…";
                    At(panel, sName, () => StartSwitchEmbySeason(server, detail, idx), sx, y, 150, 46, embySelectedSeasonIdx == idx);
                    sx += 162f;
                    shownSeasons++;
                }
                y += 60f;
            }
            At(panel, embyForceTranscode ? "强制兼容转码：开" : "强制兼容转码：关", () =>
            {
                embyForceTranscode = !embyForceTranscode;
                RenderEmbyDetailPopup(server, detail, episodes);
            }, 28, y, 260, 46, embyForceTranscode);
            if (episodes != null && episodes.Count > 0)
            {
                var epCountLbl = PanelText(panel, "EpCount", $"本季共 {episodes.Count} 集", Style.labelSize, Style.muted);
                Box(epCountLbl.rectTransform, 304, y, 240, 46);
            }
            y += 60f;

            if (episodes == null || episodes.Count == 0)
            {
                var empty = PanelText(panel, "NoEp", "该季暂无剧集", Style.labelSize, Style.muted);
                Box(empty.rectTransform, 28, y, 400, 48);
                return;
            }
            const int perPage = 24;
            int totalPages = 1 + (episodes.Count - 1) / perPage;
            embyEpPage = Mathf.Clamp(embyEpPage, 0, totalPages - 1);
            int start = embyEpPage * perPage;
            int count = Mathf.Min(perPage, episodes.Count - start);
            const int cols = 6;
            float cw = (pw - 56f - (cols - 1) * 14f) / cols;
            for (int i = 0; i < count; i++)
            {
                int epIdx = start + i;
                var ep = episodes[epIdx];
                float ex = 28f + (i % cols) * (cw + 14f);
                float ey = y + (i / cols) * 58f;
                string label = EmbyRules.FormatEpisodeShortLabel(ep.IndexNumber, ep.IndexNumberEnd, ep.Name, epIdx + 1) +
                    (ep.ResumeSeconds > 10 ? " · 续" : "");
                At(panel, label, () => PlayEmbyEpisode(server, detail, episodes, epIdx), ex, ey, cw, 48, ep.ResumeSeconds > 10);
            }
            if (totalPages > 1)
            {
                float fy = 670f;
                if (embyEpPage > 0) At(panel, "上一批", () => { embyEpPage--; RenderEmbyDetailPopup(server, detail, episodes); }, pw - 380, fy, 116, 48);
                var pg = PanelText(panel, "Pg", $"{embyEpPage + 1} / {totalPages}", Style.labelSize, Style.muted, true);
                Box(pg.rectTransform, pw - 256, fy, 100, 48);
                if (embyEpPage + 1 < totalPages) At(panel, "下一批", () => { embyEpPage++; RenderEmbyDetailPopup(server, detail, episodes); }, pw - 148, fy, 116, 48);
            }
        }

        void OpenEmbySeasonPicker(EmbyServerEntry server, EmbyItemDetail detail)
        {
            var opts = new (string id, string label)[detail.Seasons.Count];
            for (int i = 0; i < detail.Seasons.Count; i++)
                opts[i] = (i.ToString(), detail.Seasons[i].Name);
            Choose("选择季", opts, embySelectedSeasonIdx.ToString(), picked =>
            {
                if (!int.TryParse(picked, out int idx) || idx < 0 || idx >= detail.Seasons.Count) return;
                StartSwitchEmbySeason(server, detail, idx);
            });
        }

        void StartSwitchEmbySeason(EmbyServerEntry server, EmbyItemDetail detail, int seasonIdx)
        {
            embySelectedSeasonIdx = seasonIdx;
            embyEpPage = 0;
            var panel = Popup(detail.Name, 680f);
            int ver = embyDetailVersion;
            float pw = Style.panel.x - 2 * Style.inset;
            var title = PanelText(panel, "Title", detail.Name, Style.headingSize, Style.ink);
            Box(title.rectTransform, 28, 16, pw - 200, 48);
            var loading = PanelText(panel, "Loading", $"正在加载「{detail.Seasons[seasonIdx].Name}」剧集…", Style.labelSize, Style.muted);
            Box(loading.rectTransform, 28, 110, pw - 56, 48);
            embyDetailCoroutine = StartCoroutine(SwitchEmbySeasonRoutine(server, detail, seasonIdx, ver));
        }

        IEnumerator SwitchEmbySeasonRoutine(EmbyServerEntry server, EmbyItemDetail detail, int seasonIdx, int ver)
        {
            List<EmbyEpisodeInfo> eps = null;
            yield return Network.EmbyClient.FetchEpisodes(server, detail.Id, detail.Seasons[seasonIdx].Id, (list, e) => eps = list);
            if (popover && ver == embyDetailVersion) RenderEmbyDetailPopup(server, detail, eps);
        }

        void PlayEmbyDetailItem(EmbyServerEntry server, EmbyItemDetail detail, bool fromStart, List<EmbyEpisodeInfo> episodes = null)
        {
            string uri = RemoteMediaRules.BuildEmbyItemUri(server.Id, detail.Id);
            string srcId = (embySelectedSourceIdx >= 0 && embySelectedSourceIdx < detail.Sources.Count)
                ? detail.Sources[embySelectedSourceIdx].Id : "";
            if (detail.Type == "Episode" && episodes != null && episodes.Count > 1)
            {
                int idx = episodes.FindIndex(ep => string.Equals(ep.Id, detail.Id, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    var seriesStub = new EmbyItemDetail
                    {
                        ServerId = server.Id,
                        Id = detail.SeriesId,
                        Name = string.IsNullOrEmpty(detail.SeriesName) ? detail.Name : detail.SeriesName,
                        CoverUrl = detail.CoverUrl
                    };
                    PlayEmbyEpisode(server, seriesStub, episodes, idx, startSourceId: srcId, startFromBeginning: fromStart);
                    return;
                }
            }
            Network.EmbyClient.SetPendingPlayOption(uri, srcId, embyForceTranscode);
            var media = new CatalogMedia
            {
                Source = RemoteMediaRules.EmbySourceId,
                Uri = uri,
                Value = detail.Id,
                Title = detail.Name,
                Cover = detail.CoverUrl,
                Duration = (float)detail.DurationSeconds,
                ResumeSeconds = fromStart ? 0d : detail.ResumeSeconds,
                Projection = "flat",
                Layout = "mono"
            };
            ClosePopup();
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(media, null, false, -1, new List<CatalogMedia> { media });
        }

        void PlayEmbyEpisode(EmbyServerEntry server, EmbyItemDetail series, List<EmbyEpisodeInfo> episodes, int startIndex, string startSourceId = "", bool startFromBeginning = false)
        {
            if (startFromBeginning && startIndex >= 0 && startIndex < episodes.Count)
                episodes[startIndex].ResumeSeconds = 0d;
            Network.EmbyClient.RegisterEpisodeContext(server.Id, series.Name, episodes);
            var playlist = new List<CatalogMedia>(episodes.Count);
            for (int i = 0; i < episodes.Count; i++)
            {
                var ep = episodes[i];
                string uri = RemoteMediaRules.BuildEmbyItemUri(server.Id, ep.Id);
                Network.EmbyClient.SetPendingPlayOption(uri, i == startIndex ? startSourceId : "", embyForceTranscode);
                string epLabel = EmbyRules.FormatEpisodePartLabel(ep.SeasonNumber, ep.IndexNumber, ep.IndexNumberEnd, ep.Name, i + 1);
                playlist.Add(new CatalogMedia
                {
                    Source = RemoteMediaRules.EmbySourceId,
                    Uri = uri,
                    Value = ep.Id,
                    Title = $"{series.Name} · {epLabel}",
                    Cover = string.IsNullOrEmpty(ep.CoverUrl) ? series.CoverUrl : ep.CoverUrl,
                    Duration = (float)ep.DurationSeconds,
                    ResumeSeconds = ep.ResumeSeconds,
                    Projection = "flat",
                    Layout = "mono"
                });
            }
            ClosePopup();
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(playlist[startIndex], null, false, startIndex + 1, playlist);
        }

        static string FormatDuration(double sec)
        {
            var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
            return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
        }

        void OpenEmbyManager()
        {
            var store = Network.EmbyServers;
            float panelH = Mathf.Clamp(250f + store.Servers.Count * 66f + (store.IsVaultLocked ? 72f : 0f), 320f, 760f);
            var panel = Popup("管理 Emby / Jellyfin", panelH);
            float pw = Style.panel.x - 2 * Style.inset;
            var title = PanelText(panel, "Title", "管理 Emby / Jellyfin 服务器（凭据加密存储，密码仅用于换取令牌）", Style.headingSize, Style.ink);
            Box(title.rectTransform, 28, 16, pw - 200, 48);

            float y = 78f;
            if (store.IsVaultLocked)
            {
                var warn = PanelText(panel, "Warn", "密钥库暂时不可用，已锁定写入以防清空既有凭据", Style.labelSize, new Color(1f, .78f, .35f));
                Box(warn.rectTransform, 28, y, pw - 420, 48);
                At(panel, "重试解锁", () => { store.TryRetryUnlockVault(); OpenEmbyManager(); }, pw - 380, y, 160, 48, true);
                At(panel, "重置凭据", () => Confirm("确认清空并重置所有 Emby 加密凭据？", () => { store.ForceResetVault(); OpenEmbyManager(); }), pw - 206, y, 160, 48);
                y += 66f;
            }

            At(panel, "+ 添加服务器", () => OpenEmbyEditor(null), 28, y, 200, 50, true);
            y += 68f;

            int shown = 0;
            for (int i = 0; i < store.Servers.Count && y + 58f < panelH - 16f; i++)
            {
                var s = store.Servers[i];
                bool isActive = s.Id == store.ActiveServerId;
                var rowBg = Rect(panel, "Row_" + i);
                Box(rowBg, 28, y, pw - 56, 56);
                RoundedSurface(rowBg, isActive ? new Color(1f, 1f, 1f, .16f) : new Color(1f, 1f, 1f, .07f), 12f, false);
                var lbl = PanelText(rowBg, "Lbl", $"{s.Name}   （{s.Kind} · {s.BaseUrl}）", Style.labelSize, Style.ink);
                lbl.textWrappingMode = TextWrappingModes.NoWrap;
                lbl.overflowMode = SafeEllipsis(lbl.font);
                Box(lbl.rectTransform, 18, 0, pw - 490, 56);
                At(rowBg, isActive ? "当前" : "切换", () =>
                {
                    ClosePopup();
                    embyViewsLoaded = false;
                    embySearch = "";
                    store.SetActive(s.Id);
                    Reload();
                }, pw - 456, 6, 110, 44, isActive);
                At(rowBg, "编辑", () => OpenEmbyEditor(s), pw - 334, 6, 110, 44);
                At(rowBg, "删除", () => Confirm($"删除服务器「{s.Name}」？仅移除本地配置与凭据。", () =>
                {
                    if (store.TryRemove(s.Id, out string err)) OpenEmbyManager();
                    else Feedback(err);
                }), pw - 212, 6, 110, 44);
                y += 64f;
                shown++;
            }
            if (store.Servers.Count == 0)
            {
                var empty = PanelText(panel, "Empty", "暂无服务器。点击「+ 添加服务器」，或在电脑端 ABPlayer 设置 → 网盘与 Emby 中一键同步。", Style.labelSize, Style.muted);
                Box(empty.rectTransform, 28, y + 12, pw - 56, 48);
            }
        }

        void OpenEmbyEditor(EmbyServerEntry editing)
        {
            string authMode = editing != null && editing.AuthMode == RemoteMediaRules.AuthApiKey
                ? RemoteMediaRules.AuthApiKey : RemoteMediaRules.AuthPassword;
            var panel = Popup(editing == null ? "添加 Emby / Jellyfin" : $"编辑：{editing.Name}", 560f);
            float pw = Style.panel.x - 2 * Style.inset;
            var heading = PanelText(panel, "Title", editing == null ? "添加 Emby / Jellyfin 服务器" : $"编辑：{editing.Name}", Style.headingSize, Style.ink);
            Box(heading.rectTransform, 28, 16, pw - 200, 48);

            var nameIn = CreatePopupField(panel, "名称", editing?.Name ?? "", "如：客厅 Emby（留空自动读取）", 84);
            var urlIn = CreatePopupField(panel, "地址", editing?.BaseUrl ?? "", "http(s)://主机:8096 或 /emby", 150);
            var userIn = CreatePopupField(panel, "用户名", editing?.Username ?? "", "API Key 模式可选（用于匹配用户）", 216);
            var secretIn = CreatePopupField(panel, "密码 / Key", "", editing != null ? "留空保持原令牌" : "输入密码或 API Key", 282, secret: true);

            var modeLbl = PanelText(panel, "ModeLbl", "登录方式", Style.labelSize, Style.ink);
            Box(modeLbl.rectTransform, 28, 352, 220, 48);
            Button pwdBtn = null, keyBtn = null;
            pwdBtn = At(panel, "用户名密码", () => { authMode = RemoteMediaRules.AuthPassword; SetPillSelected(pwdBtn, true); SetPillSelected(keyBtn, false); }, 260, 352, 170, 48, authMode == RemoteMediaRules.AuthPassword);
            keyBtn = At(panel, "API Key", () => { authMode = RemoteMediaRules.AuthApiKey; SetPillSelected(pwdBtn, false); SetPillSelected(keyBtn, true); }, 444, 352, 150, 48, authMode == RemoteMediaRules.AuthApiKey);

            var statusTxt = PanelText(panel, "Status", "", Style.labelSize, Style.muted);
            Box(statusTxt.rectTransform, 28, 418, pw - 56, 36);

            void Save()
            {
                string rawSecret = secretIn.text ?? "";
                if (editing != null && string.IsNullOrEmpty(rawSecret) &&
                    RemoteMediaRules.TryNormalizeBaseUrl(urlIn.text, out string norm) &&
                    norm == editing.BaseUrl &&
                    ((authMode == RemoteMediaRules.AuthApiKey && editing.AuthMode == RemoteMediaRules.AuthApiKey) ||
                     (authMode == RemoteMediaRules.AuthPassword && editing.AuthMode == RemoteMediaRules.AuthToken)))
                {
                    var keep = editing.CloneMeta();
                    keep.Name = string.IsNullOrWhiteSpace(nameIn.text) ? editing.Name : nameIn.text.Trim();
                    keep.Username = (userIn.text ?? "").Trim();
                    if (!Network.EmbyServers.TrySave(keep, "", preserveExistingSecret: true, out string err))
                    {
                        statusTxt.text = err;
                        return;
                    }
                    ClosePopup();
                    Feedback("已更新服务器");
                    Show();
                    return;
                }

                var draft = new EmbyServerEntry
                {
                    Id = editing?.Id ?? Guid.NewGuid().ToString("D"),
                    Kind = RemoteMediaRules.KindEmby,
                    Name = nameIn.text,
                    BaseUrl = urlIn.text,
                    Username = userIn.text,
                    UserId = editing?.UserId ?? "",
                    AuthMode = authMode
                };
                statusTxt.text = "正在验证并登录…";
                StartCoroutine(Network.EmbyClient.AuthenticateAndProbe(draft, rawSecret, 8, res =>
                {
                    if (!statusTxt) return;
                    if (res == null || !res.Ok)
                    {
                        statusTxt.text = "验证失败：" + (res?.Error ?? "未知错误");
                        return;
                    }
                    draft.Kind = res.DetectedKind;
                    if (string.IsNullOrWhiteSpace(draft.Name) && !string.IsNullOrWhiteSpace(res.ServerName))
                        draft.Name = res.ServerName;
                    draft.UserId = res.UserId;
                    draft.AuthMode = authMode == RemoteMediaRules.AuthApiKey ? RemoteMediaRules.AuthApiKey : RemoteMediaRules.AuthToken;
                    if (!Network.EmbyServers.TrySave(draft, res.AccessToken, preserveExistingSecret: false, out string err))
                    {
                        statusTxt.text = err;
                        return;
                    }
                    Network.EmbyServers.SetActive(draft.Id);
                    embyViewsLoaded = false;
                    embySearch = "";
                    ClosePopup();
                    Feedback($"已连接 {draft.Name}");
                    Show();
                }));
            }

            At(panel, "验证并保存", Save, 28, 474, 180, 52, true);
            At(panel, "返回", OpenEmbyManager, 224, 474, 120, 52);
        }
    }
}
