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
    public sealed partial class CatalogHomeView
    {
        readonly List<ExternalModeInfo> extAllModes = new();
        readonly List<ExternalModeInfo> extModes = new();
        readonly List<ExternalChannelTab> extChannels = new();
        string extModeId = "";
        string extChannelId = "";
        readonly Dictionary<string, string> extSelections = new(StringComparer.Ordinal);
        List<ExternalFilterGroup> extFilters = new();
        string extAuthorChannel = "", extAuthorName = "", extAuthorAvatar = "", extAuthorSubtitle = "";
        RawImage extAuthorHeaderAvatar;
        TMP_Text extAuthorHeaderTitle;
        bool extAuthorHasReturnSnapshot;
        int extAuthorReturnEndpointVersion = -1;
        string extAuthorReturnModeId = "", extAuthorReturnChannelId = "", extAuthorReturnSearch = "", extAuthorReturnNext = "";
        float extAuthorReturnOffset;
        readonly List<CatalogMedia> extAuthorReturnItems = new();
        bool extModesLoaded;
        bool extChannelsLoaded;
        bool extFavMode;
        bool extFavBindingActiveLocal;
        int extEndpointVersion = -1;
        bool extPendingAuthRefresh;
        Coroutine extQrCoroutine;
        Texture2D extQrTexture;
        int extDetailRouteIndex;
        int extDetailPage;
        int extDetailRequestVersion;
        const string ShortColumnsKey = "ABPlayer.External.ShortFeedColumns";
        int? shortColumns;
        int ShortColumns => shortColumns ??= !Network.ExternalSources.IsPreview &&
            PlayerPrefs.GetInt(ShortColumnsKey, 2) == 5 ? 5 : 2;

        bool IsShortFeed => InExternalSource && !extFavMode && string.IsNullOrEmpty(State.Search) && extAuthorChannel.Length == 0 &&
            string.Equals(CurrentExternalChannel()?.Kind, "short_feed", StringComparison.OrdinalIgnoreCase);
        bool IsDoubleColumnFeed => IsShortFeed && ShortColumns == 2;

        public bool InExternalSource => Source == ExternalSourceRules.SourceId && !InTasks;
        public bool InExternalFavorites => InExternalSource && extFavMode;
        public bool InExternalAuthorSpace => InExternalSource && !extFavMode && extAuthorChannel.Length > 0;
        public string ActiveExternalAuthorChannel => InExternalAuthorSpace ? extAuthorChannel : "";

        public bool IsExternalPortraitGrid
        {
            get
            {
                if (!InExternalSource) return false;
                if (!extFavMode)
                {
                    var mode = CurrentExternalMode();
                    if (mode != null && (mode.IsVertical || mode.HasCapability("short_drama")))
                        return true;
                    var ch = CurrentExternalChannel();
                    if (ch != null && string.Equals(ch.Kind, "short_feed", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                if (State?.Items != null && State.Items.Count > 0)
                {
                    int sample = Mathf.Min(6, State.Items.Count);
                    int portrait = 0;
                    for (int i = 0; i < sample; i++)
                    {
                        var item = State.Items[i];
                        var meta = Network?.ExternalClient?.GetMeta(item);
                        bool itemPortrait = meta != null
                            ? ExternalSourceRules.IsPortraitAspect(meta.Aspect, meta.IsVertical)
                            : (item != null && item.ExternalCoverAspect > 0f && item.ExternalCoverAspect < 0.95f);
                        if (itemPortrait)
                            portrait++;
                    }
                    return portrait * 2 > sample;
                }
                return false;
            }
        }

        ExternalModeInfo CurrentExternalMode()
        {
            for (int i = 0; i < extModes.Count; i++)
                if (extModes[i].Id == extModeId) return extModes[i];
            return extModes.Count > 0 ? extModes[0] : null;
        }

        ExternalModeInfo FindExternalMode(string modeId)
        {
            if (string.IsNullOrEmpty(modeId)) return CurrentExternalMode();
            for (int i = 0; i < extModes.Count; i++)
                if (extModes[i].Id == modeId) return extModes[i];
            for (int i = 0; i < extAllModes.Count; i++)
                if (extAllModes[i].Id == modeId) return extAllModes[i];
            return null;
        }

        void SyncVisibleExternalModes(string epId)
        {
            extModes.Clear();
            if (extAllModes.Count == 0) return;
            var hidden = Network?.ExternalSources?.GetHiddenModes(epId);
            var visibleIds = ExternalSourceRules.FilterVisibleIds(
                extAllModes.Select(m => m.Id).ToList(),
                hidden);
            var byId = new Dictionary<string, ExternalModeInfo>(extAllModes.Count, StringComparer.Ordinal);
            for (int i = 0; i < extAllModes.Count; i++)
            {
                var m = extAllModes[i];
                if (m != null && !string.IsNullOrEmpty(m.Id) && !byId.ContainsKey(m.Id))
                    byId[m.Id] = m;
            }
            for (int i = 0; i < visibleIds.Count; i++)
                if (byId.TryGetValue(visibleIds[i], out var item))
                    extModes.Add(item);
        }

        static string ExternalSiteScopeKey(string epId, string modeId) =>
            string.IsNullOrEmpty(epId) || string.IsNullOrEmpty(modeId) ? "" : $"{epId}::site:{modeId}";

        void ApplyExternalSiteOrder(string epId, string modeId, ExternalFilterGroup siteGroup)
        {
            if (siteGroup == null || siteGroup.Options.Count <= 1) return;
            string scope = ExternalSiteScopeKey(epId, modeId);
            if (string.IsNullOrEmpty(scope)) return;
            var currentIds = siteGroup.Options.Select(o => o.id).ToList();
            var orderedIds = Network.ExternalSources.OrderScopedIds(scope, currentIds);
            var byId = new Dictionary<string, (string id, string label)>(siteGroup.Options.Count, StringComparer.Ordinal);
            for (int i = 0; i < siteGroup.Options.Count; i++)
            {
                var opt = siteGroup.Options[i];
                if (!byId.ContainsKey(opt.id)) byId[opt.id] = opt;
            }
            siteGroup.Options.Clear();
            for (int i = 0; i < orderedIds.Count; i++)
                if (byId.TryGetValue(orderedIds[i], out var opt))
                    siteGroup.Options.Add(opt);
        }

        ExternalFilterGroup CurrentExternalSiteFilterGroup()
        {
            for (int i = 0; i < extFilters.Count; i++)
                if (string.Equals(extFilters[i].Key, "site", StringComparison.OrdinalIgnoreCase) &&
                    extFilters[i].Options.Count > 0)
                    return extFilters[i];
            return null;
        }

        bool HasRow3ExternalFilters()
        {
            for (int i = 0; i < extFilters.Count; i++)
                if (!string.Equals(extFilters[i].Key, "site", StringComparison.OrdinalIgnoreCase) &&
                    extFilters[i].Options.Count > 0)
                    return true;
            return false;
        }

        string ResolveExternalModeId(CatalogMedia media)
        {
            if (media != null)
            {
                if (!string.IsNullOrEmpty(media.ExternalModeId)) return media.ExternalModeId;
                var meta = Network?.ExternalClient?.GetMeta(media);
                if (!string.IsNullOrEmpty(meta?.ModeId)) return meta.ModeId;
                if (ExternalSourceRules.TryParseItemUri(media.Uri, out var parsedMode, out _, out _, out _) &&
                    !string.IsNullOrEmpty(parsedMode))
                    return parsedMode;
            }
            return extModeId;
        }

        string ResolveExternalAuthorChannel(CatalogMedia media)
        {
            if (media == null) return "";
            if (!string.IsNullOrEmpty(media.ExternalAuthorChannel)) return media.ExternalAuthorChannel;
            if (!string.IsNullOrEmpty(media.ExternalAuthorId))
                return ExternalSourceRules.AuthorChannelForId(media.ExternalAuthorId);
            var meta = Network?.ExternalClient?.GetMeta(media);
            return ExternalSourceRules.AuthorChannelForId(meta?.AuthorId);
        }

        public bool CanOpenExternalAuthor(CatalogMedia media, bool allowCurrentAuthor = false)
        {
            if (media == null || media.Group != null ||
                !string.Equals(media.Source, ExternalSourceRules.SourceId, StringComparison.OrdinalIgnoreCase))
                return false;
            if (Network?.ExternalSources?.HasAnyEndpoint != true) return false;
            string channel = ResolveExternalAuthorChannel(media);
            if (!ExternalSourceRules.IsAuthorChannel(channel)) return false;
            if (!allowCurrentAuthor && InExternalAuthorSpace &&
                string.Equals(extAuthorChannel, channel, StringComparison.Ordinal))
                return false;
            if (!string.IsNullOrEmpty(media.ExternalAuthorChannel)) return true;
            string modeId = ResolveExternalModeId(media);
            var mode = FindExternalMode(modeId);
            return mode != null && ExternalSourceRules.SupportsAuthorFeed(mode.Group, mode.Capabilities);
        }

        public void OpenExternalAuthor(CatalogMedia media)
        {
            if (!CanOpenExternalAuthor(media, allowCurrentAuthor: true)) return;
            string channel = ResolveExternalAuthorChannel(media);
            string modeId = ResolveExternalModeId(media);
            bool isUserCard = !string.IsNullOrEmpty(media.ExternalAuthorChannel);
            string displayName = isUserCard
                ? (media.Title ?? "")
                : (!string.IsNullOrEmpty(media.ExternalRawAuthor) ? media.ExternalRawAuthor : (media.Author ?? ""));
            string avatarUrl = isUserCard
                ? (!string.IsNullOrEmpty(media.Cover) ? media.Cover : (media.Avatar ?? ""))
                : (media.Avatar ?? "");

            bool enteringFromBrowse = !InExternalAuthorSpace && !extFavMode && Source == ExternalSourceRules.SourceId && !InTasks;
            extFavMode = false;
            if (enteringFromBrowse && State != null)
            {
                extAuthorReturnEndpointVersion = Network.ExternalSources.StateVersion;
                extAuthorReturnModeId = extModeId;
                extAuthorReturnChannelId = extChannelId;
                extAuthorReturnSearch = State.Search ?? "";
                extAuthorReturnNext = State.Next ?? "";
                extAuthorReturnOffset = visible && Grid ? Offset : State.Offset;
                extAuthorReturnItems.Clear();
                extAuthorReturnItems.AddRange(State.Items);
                extAuthorHasReturnSnapshot = State.Loaded && State.Items.Count > 0;
            }
            else if (!InExternalAuthorSpace)
            {
                extAuthorHasReturnSnapshot = false;
                extAuthorReturnItems.Clear();
            }

            Remember();
            InTasks = false;
            Source = ExternalSourceRules.SourceId;
            EnsureState();
            bool sameAuthorLoaded = InExternalAuthorSpace &&
                string.Equals(extAuthorChannel, channel, StringComparison.Ordinal) &&
                (string.IsNullOrEmpty(modeId) || string.Equals(extModeId, modeId, StringComparison.Ordinal)) &&
                State != null && State.Loaded && State.Items.Count > 0;
            if (!sameAuthorLoaded)
            {
                if (!string.IsNullOrEmpty(modeId) && modeId != extModeId)
                {
                    extModeId = modeId;
                    extChannelId = "";
                    extChannels.Clear();
                    extChannelsLoaded = false;
                    extSelections.Clear();
                    extFilters.Clear();
                }

                extAuthorChannel = channel;
                extAuthorName = displayName.Trim();
                extAuthorAvatar = avatarUrl.Trim();
                extAuthorSubtitle = "";
                State.Search = "";
                State.Invalidate();
            }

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
        }

        ExternalChannelTab CurrentExternalChannel()
        {
            for (int i = 0; i < extChannels.Count; i++)
                if (extChannels[i].Id == extChannelId) return extChannels[i];
            return extChannels.Count > 0 ? extChannels[0] : null;
        }

        void OnExternalSourcesChanged()
        {
            if (!ready) return;
            OnLoungeExternalSourcesChanged();
            var store = Network.ExternalSources;
            if (extEndpointVersion != store.StateVersion)
            {
                extEndpointVersion = store.StateVersion;
                ResetExternalBrowseState();
            }
            if (!store.HasAnyEndpoint && Source == ExternalSourceRules.SourceId)
            {
                ClosePopup();
                var vis = Repository.Capabilities.VisibleRailRoutes(false);
                Source = CatalogRailRules.ResolveFallbackContentRoute(vis);
                EnsureState();
                rail?.Refresh();
                if (visible) Show();
                else rebuildOnReturn = true;
                return;
            }
            rail?.Refresh();
            if (InExternalSource)
            {
                if (visible) Show();
                else rebuildOnReturn = true;
            }
        }

        void ResetExternalBrowseState()
        {
            ResetExternalFilters();
            StopExternalQrLogin();
            extDetailRequestVersion++;
            extAllModes.Clear();
            extModes.Clear();
            extChannels.Clear();
            extModeId = "";
            extChannelId = "";
            extModesLoaded = false;
            extChannelsLoaded = false;
            Network?.ExternalClient?.ClearCache();
            if (states.TryGetValue(ExternalSourceRules.SourceId + "/" + ExternalSourceRules.SourceId, out var st))
            {
                st.Search = "";
                st.Invalidate();
            }
        }

        void CleanupExternalPopupState()
        {
            StopExternalQrLogin();
            extDetailRequestVersion++;
        }

        void StopExternalQrLogin()
        {
            if (extQrCoroutine != null)
            {
                StopCoroutine(extQrCoroutine);
                extQrCoroutine = null;
            }
            if (extQrTexture != null)
            {
                Destroy(extQrTexture);
                extQrTexture = null;
            }
        }

        bool CanUseProviderAuth(ExternalSourceEndpoint ep, ExternalModeInfo mode) =>
            ep != null && mode != null && ep.Kind == ExternalEndpointKind.LocalBoundService &&
            ExternalSourceRules.SupportsAuthMode(ep.HasAuthUi, ep.AuthModes, mode.CanImport, mode.Id);

        internal void OnExternalAppResumed()
        {
            OnLoungeAppResumed();
            if (!extPendingAuthRefresh) return;
            extPendingAuthRefresh = false;
            ResetExternalFilters();
            Network?.ExternalClient?.ClearCache();
            if (!InExternalSource)
            {
                if (states.TryGetValue(ExternalSourceRules.SourceId + "/" + ExternalSourceRules.SourceId, out var previous))
                    previous.Invalidate();
                extModesLoaded = false;
                extChannelsLoaded = false;
                extChannels.Clear();
                return;
            }
            if (visible) RefreshExternal(forceMetadata: true);
            else
            {
                extModesLoaded = false;
                extChannelsLoaded = false;
                extChannels.Clear();
                State?.Invalidate();
                rebuildOnReturn = true;
            }
        }

        void ClearExternalAuthorState(bool clearReturnSnapshot)
        {
            extAuthorChannel = extAuthorName = extAuthorAvatar = extAuthorSubtitle = "";
            extAuthorHeaderAvatar = null;
            extAuthorHeaderTitle = null;
            if (clearReturnSnapshot)
            {
                extAuthorHasReturnSnapshot = false;
                extAuthorReturnEndpointVersion = -1;
                extAuthorReturnModeId = extAuthorReturnChannelId = extAuthorReturnSearch = extAuthorReturnNext = "";
                extAuthorReturnOffset = 0f;
                extAuthorReturnItems.Clear();
            }
        }

        void UpdateExternalAuthorToolbarHeader()
        {
            if (!InExternalAuthorSpace) return;
            if (extAuthorHeaderTitle)
                extAuthorHeaderTitle.text = ExternalSourceRules.FormatAuthorHeader(extAuthorName, extAuthorSubtitle);
            if (extAuthorHeaderAvatar && !string.IsNullOrEmpty(extAuthorAvatar))
                Network.BindCover(extAuthorHeaderAvatar, extAuthorAvatar, Style.cardTemplate ? Style.cardTemplate.Avatar.texture as Texture2D : null);
        }

        void ResetExternalFilters()
        {
            extSelections.Clear();
            extFilters.Clear();
            ClearExternalAuthorState(clearReturnSnapshot: true);
        }

        void SelectExternalFilter(string key, string id)
        {
            ClosePopup();
            if (string.Equals(key, "site", StringComparison.OrdinalIgnoreCase))
            {
                string epId = Network?.ExternalSources?.ActiveEndpoint?.Id ?? "";
                string scope = ExternalSiteScopeKey(epId, extModeId);
                if (!string.IsNullOrEmpty(scope))
                    Network.ExternalSources.SetSavedScopedSelection(scope, id);
                // Switching TVBox sub-site invalidates site-specific category/folder selections.
                extSelections.Clear();
            }
            extSelections[key] = id;
            State.Invalidate();
            Show();
        }

        void BuildExternalFilters(float y, float height, float right)
        {
            ExternalSourceRules.SplitFilterHierarchy(
                extFilters.Where(g => g.Options.Count > 0).Select(g => g.Key).ToList(),
                out _,
                out string primaryKey,
                out var secondaryKeys);

            float x = Style.inset;
            ExternalFilterGroup primaryGroup = !string.IsNullOrEmpty(primaryKey)
                ? extFilters.Find(g => g.Key == primaryKey)
                : null;
            var secondaryGroups = new List<ExternalFilterGroup>(secondaryKeys.Count);
            for (int i = 0; i < secondaryKeys.Count; i++)
            {
                var sg = extFilters.Find(g => g.Key == secondaryKeys[i]);
                if (sg != null && sg.Options.Count > 0) secondaryGroups.Add(sg);
            }

            // Render secondary filters anchored on the right of Row 3 so primary category pills expand cleanly on the left.
            float secRight = right;
            const int maxInlineSecondary = 3;
            int secCount = Mathf.Min(maxInlineSecondary, secondaryGroups.Count);
            for (int i = secCount - 1; i >= 0; i--)
            {
                var sg = secondaryGroups[i];
                string sel = extSelections.TryGetValue(sg.Key, out string v) && sg.Options.Exists(o => o.id == v)
                    ? v : sg.Options[0].id;
                string activeLabel = sg.Options.Find(o => o.id == sel).label ?? sg.Label ?? sg.Key;
                bool isDefault = sel == sg.Options[0].id;
                string btnText = isDefault && !string.IsNullOrEmpty(sg.Label) ? $"{sg.Label}·{activeLabel}" : activeLabel;
                float bw = Mathf.Clamp(btnText.Length * Style.labelSize * 0.9f + 42f, 108f, 176f);
                if (secRight - bw < Style.inset + 320f) break;
                var sgCaptured = sg;
                string selCaptured = sel;
                var filterBtn = At(header, btnText, () => Choose(sgCaptured.Label ?? sgCaptured.Key, sgCaptured.Options.ToArray(), selCaptured,
                    id => SelectExternalFilter(sgCaptured.Key, id)), secRight - bw, y, bw, height, !isDefault);
                if (Style.dropdownChevron) AddDropdownChevron(filterBtn, bw);
                secRight -= bw + 12f;
            }

            float primaryRight = secRight;
            if (primaryGroup != null && primaryGroup.Options.Count > 0)
            {
                string selected = extSelections.TryGetValue(primaryGroup.Key, out string value) &&
                                  primaryGroup.Options.Exists(o => o.id == value)
                    ? value : primaryGroup.Options[0].id;
                var options = primaryGroup.Options;
                if (CurrentExternalChannel()?.Kind == "mine")
                    options = options.OrderBy(o => o.id == "likes" ? 0 : o.id == "collect" ? 1 : 2).ToList();
                bool selectedVisible = false;
                int shown = 0;
                foreach (var option in options)
                {
                    float width = Mathf.Clamp(option.label.Length * Style.labelSize + 34f, 88f, 204f);
                    bool needMoreReserve = shown + 1 < options.Count;
                    if (x + width + (needMoreReserve ? 120f : 0f) > primaryRight) break;
                    string optId = option.id;
                    At(header, option.label, () => SelectExternalFilter(primaryGroup.Key, optId),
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
                            id => SelectExternalFilter(primaryGroup.Key, id)), x, y, w, height, !selectedVisible);
                        if (Style.dropdownChevron) AddDropdownChevron(moreBtn, w);
                    }
                }
                return;
            }

            // Fallback when all non-site groups are secondary dropdowns without a primary category key.
            for (int i = secCount; i < secondaryGroups.Count; i++)
            {
                var group = secondaryGroups[i];
                string selected = extSelections.TryGetValue(group.Key, out string value) ? value : group.Options[0].id;
                string label = group.Options.Find(o => o.id == selected).label ?? group.Label ?? group.Key;
                float w = Mathf.Min(168f, primaryRight - x);
                if (w < 64f) break;
                var filterBtn = At(header, label, () => Choose(group.Label ?? group.Key, group.Options.ToArray(), selected,
                    id => SelectExternalFilter(group.Key, id)), x, y, w, height, selected != group.Options[0].id);
                if (Style.dropdownChevron) AddDropdownChevron(filterBtn, w);
                x += w + 12f;
            }
        }

        void BackFromExternalAuthor()
        {
            bool canRestore = extAuthorHasReturnSnapshot &&
                extAuthorReturnEndpointVersion == Network.ExternalSources.StateVersion &&
                extAuthorReturnItems.Count > 0 &&
                (string.IsNullOrEmpty(extAuthorReturnModeId) || extAuthorReturnModeId == extModeId);
            if (canRestore)
            {
                extModeId = extAuthorReturnModeId;
                extChannelId = extAuthorReturnChannelId;
                State.Search = extAuthorReturnSearch;
                State.Next = extAuthorReturnNext;
                State.Offset = extAuthorReturnOffset;
                State.Message = "";
                State.Loading = false;
                State.Loaded = true;
                State.Version++;
                State.Items.Clear();
                State.Items.AddRange(extAuthorReturnItems);
                ClearExternalAuthorState(clearReturnSnapshot: true);
                Show();
                return;
            }
            string restoreSearch = extAuthorHasReturnSnapshot && extAuthorReturnEndpointVersion == Network.ExternalSources.StateVersion
                ? extAuthorReturnSearch
                : "";
            ClearExternalAuthorState(clearReturnSnapshot: true);
            State.Search = restoreSearch;
            Reload();
        }

        string ExternalEmptyMessage()
        {
            if (extFavMode)
                return string.IsNullOrEmpty(State.Search)
                    ? "暂无收藏的第三方源视频\n可在视频播放控制栏或选集弹窗中点击「收藏 / 机内收藏」添加"
                    : "机内收藏中没有匹配的视频";
            if (extAuthorChannel.Length > 0) return "该作者暂无可见作品";
            foreach (var group in extFilters)
                if (extSelections.TryGetValue(group.Key, out string id) && !string.IsNullOrEmpty(id))
                    return $"「{group.Options.Find(o => o.id == id).label}」暂无可见内容";
            return "没有匹配内容";
        }

        int CountExternalFavorites()
        {
            int count = 0;
            foreach (var m in Repository.Favorites)
                if (m != null && string.Equals(m.Source, ExternalSourceRules.SourceId, StringComparison.OrdinalIgnoreCase))
                    count++;
            return count;
        }

        List<CatalogMedia> CollectExternalFavorites(string searchQuery)
        {
            var raw = new List<CatalogMedia>();
            foreach (var m in Repository.Favorites)
            {
                if (m == null || !string.Equals(m.Source, ExternalSourceRules.SourceId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!ExternalSourceRules.MatchesVideoFavoriteSearch(
                        m.Title, m.Author, m.ExternalRawAuthor, m.ExternalEndpointName, searchQuery))
                    continue;
                raw.Add(m);
            }
            return raw
                .Select((item, idx) => (item, idx))
                .OrderByDescending(x => x.item.FavoritedAtUtcMs)
                .ThenBy(x => x.item.FavoritedAtUtcMs > 0L ? 0 : -x.idx)
                .Select(x => x.item)
                .ToList();
        }

        bool NeedsActiveLocalEndpointBindForFavorites(IReadOnlyList<CatalogMedia> items)
        {
            var activeEp = Network?.ExternalSources?.ActiveEndpoint;
            if (activeEp == null || activeEp.Kind != ExternalEndpointKind.LocalBoundService || !string.IsNullOrEmpty(activeEp.Origin))
                return false;
            if (items == null) return false;
            for (int i = 0; i < items.Count; i++)
            {
                var m = items[i];
                if (m == null || !string.Equals(m.Source, ExternalSourceRules.SourceId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.IsNullOrEmpty(m.ExternalEndpointId) || string.Equals(m.ExternalEndpointId, activeEp.Id, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        internal void EnsureExternalFavoritesCoversReady()
        {
            if (extFavBindingActiveLocal || Network?.ExternalClient == null) return;
            if (!NeedsActiveLocalEndpointBindForFavorites(State?.Items)) return;
            extFavBindingActiveLocal = true;
            StartCoroutine(BindActiveLocalForFavoriteCoversRoutine());
        }

        IEnumerator BindActiveLocalForFavoriteCoversRoutine()
        {
            try
            {
                yield return Network.ExternalClient.EnsureReady((_, _) => { });
            }
            finally
            {
                extFavBindingActiveLocal = false;
            }
            if (!visible) yield break;
            if (Source == "bilibili" && State?.Tab == "favorites")
            {
                UpdateCached();
                DrawGrid(false);
            }
            else if (InExternalFavorites)
            {
                SyncExternalFavoritesGridIfActive(redrawGrid: true, rebuildToolbar: false);
            }
        }

        internal void SyncExternalFavoritesGridIfActive(bool redrawGrid, bool rebuildToolbar)
        {
            if (InExternalFavorites &&
                states.TryGetValue(ExternalSourceRules.SourceId + "/" + ExternalSourceRules.SourceId, out var extState))
            {
                extState.Items.Clear();
                extState.Items.AddRange(CollectExternalFavorites((extState.Search ?? "").Trim()));
                extState.Next = "";
                extState.Message = "";
                extState.Loaded = true;
                extState.Loading = false;
                if (redrawGrid && visible && ReferenceEquals(State, extState))
                {
                    ConfigureBrowserCells();
                    DrawGrid(false);
                }
            }
            if (rebuildToolbar && visible && InExternalSource && header && !popover && !IsSearchEditing)
            {
                pendingToolbarRebuild = false;
                Clear(header);
                BuildToolbar();
            }
        }

        void ToggleExternalFavoritesMode()
        {
            extFavMode = !extFavMode;
            if (extFavMode)
                ClearExternalAuthorState(clearReturnSnapshot: true);
            State.Search = "";
            State.Invalidate();
            ConfigureBrowserCells();
            Show();
        }

        void BuildExternalToolbar(float y, float height, float reserve)
        {
            extAuthorHeaderAvatar = null;
            extAuthorHeaderTitle = null;
            var store = Network.ExternalSources;
            var ep = store.ActiveEndpoint;
#if ABPLAYER_PICO
            if (DouyinLayout)
            {
                BuildDouyinToolbar();
                return;
            }
#endif
            float left = Style.inset;
            float right = Style.panel.x - Style.inset - reserve;
            float gap = 14f;
            float row2Y = 105f;
            bool showFilters = !extFavMode && HasRow3ExternalFilters() && extAuthorChannel.Length == 0 && string.IsNullOrEmpty(State.Search);
            Presentation.SetHeaderHeight(Style.localHeader + (showFilters ? height + 14f : 0f));
            if (showFilters) BuildExternalFilters(row2Y + height + 14f, height, right);

            // Row 1: Endpoint selector / badge + mode tabs + on-device favorites shortcut + search box.
            string epLabel = ep != null ? ep.Name : ExternalSourceRules.DefaultDisplayName;
            bool multiEp = store.Endpoints.Count > 1;
            float epW = Mathf.Clamp(epLabel.Length * Style.labelSize * 0.9f + (multiEp ? 52f : 36f), 118f, 220f);
            var epBtn = At(header, epLabel, OpenExternalEndpointMenu, left, y, epW, height, true);
            if (multiEp && Style.dropdownChevron) AddDropdownChevron(epBtn, epW);
            left += epW + gap;

            float searchW = Mathf.Min(420f, Style.searchSize.x * 0.78f);
            float searchX = right - searchW;
            search = Input(header, State.Search, extFavMode ? "搜索机内收藏视频" : "搜索当前第三方源", Style, OnSearchSubmitted);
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

            int extFavCount = CountExternalFavorites();
            string extFavLabel = ComicFavoriteRules.FormatToolbarBadge(extFavCount);
            float extFavW = Mathf.Clamp(extFavLabel.Length * Style.labelSize * 0.92f + 34f, 118f, 174f);
            float extFavX = searchX - gap - extFavW;
            At(header, extFavLabel, ToggleExternalFavoritesMode, extFavX, y, extFavW, height, extFavMode);

            float modeRight = extFavX - gap;
            if (extModes.Count > 0)
            {
                bool canManageModes = extAllModes.Count > 1;
                float actionReserve = canManageModes ? 108f + gap : 0f;
                int shown = 0;
                for (int i = 0; i < extModes.Count; i++)
                {
                    var m = extModes[i];
                    string lbl = m.DisplayName;
                    float w = Mathf.Clamp(lbl.Length * Style.labelSize + 30f, 82f, 168f);
                    if (left + w + actionReserve > modeRight) break;
                    string captured = m.Id;
                    At(header, lbl, () => SelectExternalMode(captured), left, y, w, height, !extFavMode && captured == extModeId);
                    left += w + gap;
                    shown++;
                }
                if (canManageModes)
                {
                    bool overflow = shown < extModes.Count;
                    bool selectedHidden = !extFavMode && overflow && extModes.FindIndex(m => m.Id == extModeId) >= shown;
                    string actionLbl = overflow
                        ? (selectedHidden ? (CurrentExternalMode()?.DisplayName ?? "更多") : "更多")
                        : "排序";
                    float actionW = overflow ? 108f : 86f;
                    var modeBtn = At(header, actionLbl, () => OpenExternalModeMenu(), left, y, actionW, height, selectedHidden);
                    modeBtn.name = overflow ? "更多来源模式" : "排序子源";
                }
            }
            else if (State.Loading && !extFavMode)
            {
                var loadingTxt = PanelText(header, "ExtLoading", "正在读取模式列表…", Style.labelSize, Style.muted);
                Box(loadingTxt.rectTransform, left, y, Mathf.Max(120f, modeRight - left), height);
            }

            // Row 2: Channel tabs (or favorites / search indicator) + right-side login / refresh buttons.
            float r2Right = right;
            var extRefreshBtn = At(header, "刷新", () => RefreshExternal(forceMetadata: !extFavMode && extAuthorChannel.Length == 0), r2Right - 96f, row2Y, 96f, height);
            extRefreshBtn.name = "刷新";
            r2Right -= 108f;
#if ABPLAYER_PICO
            if (CanShowDouyin)
            {
                At(header, "手机版", ToggleDouyinLayout, r2Right - 112f, row2Y, 112f, height);
                r2Right -= 124f;
            }
#endif

            if (extFavMode)
            {
                float r2FavLeft = Style.inset;
                if (!string.IsNullOrEmpty(State.Search))
                {
                    At(header, "← 清除搜索", () => { State.Search = ""; Reload(); }, r2FavLeft, row2Y, 146f, height, true);
                    r2FavLeft += 160f;
                    var favSearchTxt = PanelText(header, "ExtFavSearchLabel", $"搜索收藏：{State.Search}", Style.labelSize, Style.ink);
                    Box(favSearchTxt.rectTransform, r2FavLeft, row2Y, Mathf.Max(100f, r2Right - r2FavLeft), height);
                    return;
                }
                var favCaption = PanelText(
                    header,
                    "ExtFavCaption",
                    $"机内收藏  ·  共 {extFavCount} 个第三方源视频（保存在头显本机，也可在「B站 → 我的 → 头显本地收藏」查看）",
                    Style.labelSize,
                    Style.muted);
                Box(favCaption.rectTransform, r2FavLeft, row2Y, Mathf.Max(140f, r2Right - r2FavLeft), height);
                return;
            }

            var activeMode = CurrentExternalMode();
            bool canProviderAuth = CanUseProviderAuth(ep, activeMode);
            if (activeMode != null && ExternalSourceRules.ShouldShowModeAuth(
                    activeMode.SignedIn, activeMode.NeedsLogin, activeMode.CanQr,
                    activeMode.HasCapability("qr_login"), canProviderAuth))
            {
                string authLbl = ExternalSourceRules.ResolveModeActionLabel(activeMode.Id, activeMode.SignedIn, canProviderAuth);
                float authW = Mathf.Clamp(authLbl.Length * Style.labelSize + 36f, 96f, 136f);
                At(header, authLbl, () => OpenExternalAuthPopup(activeMode), r2Right - authW, row2Y, authW, height, activeMode.SignedIn);
                r2Right -= authW + 12f;
            }

            var siteFilterGroup = string.IsNullOrEmpty(State.Search) && extAuthorChannel.Length == 0
                ? CurrentExternalSiteFilterGroup()
                : null;
            if (siteFilterGroup != null)
            {
                string activeSiteId = extSelections.TryGetValue(siteFilterGroup.Key, out string sid) &&
                                      siteFilterGroup.Options.Exists(o => o.id == sid)
                    ? sid : siteFilterGroup.Options[0].id;
                string activeSiteName = siteFilterGroup.Options.Find(o => o.id == activeSiteId).label ?? activeSiteId;
                string siteCaption = $"站点：{activeSiteName}";
                float siteW = Mathf.Clamp(siteCaption.Length * Style.labelSize * 0.92f + 48f, 148f, 248f);
                var siteBtn = At(header, siteCaption, () => OpenExternalSubSiteMenu(), r2Right - siteW, row2Y, siteW, height, true);
                siteBtn.name = "切换与排序子站点";
                if (Style.dropdownChevron) AddDropdownChevron(siteBtn, siteW);
                r2Right -= siteW + 12f;
            }

            float r2Left = Style.inset;
            if (!string.IsNullOrEmpty(State.Search))
            {
                At(header, "← 清除搜索", () => { State.Search = ""; Reload(); }, r2Left, row2Y, 146f, height, true);
                r2Left += 160f;
                var qTxt = PanelText(header, "ExtSearchLabel", $"搜索：{State.Search}", Style.labelSize, Style.ink);
                Box(qTxt.rectTransform, r2Left, row2Y, Mathf.Max(100f, r2Right - r2Left), height);
                return;
            }

            if (extAuthorChannel.Length > 0)
            {
                At(header, "← 返回", BackFromExternalAuthor, r2Left, row2Y, 120f, height);
                float ax = r2Left + 134f;
                const float avatarSize = 38f;
                var avatarRect = Rect(header, "Creator avatar");
                Box(avatarRect, ax, row2Y + (height - avatarSize) * 0.5f, avatarSize, avatarSize);
                extAuthorHeaderAvatar = avatarRect.gameObject.AddComponent<RawImage>();
                extAuthorHeaderAvatar.raycastTarget = false;
                if (Style.cardTemplate && Style.cardTemplate.Avatar)
                    extAuthorHeaderAvatar.material = Style.cardTemplate.Avatar.material;
                Network.BindCover(extAuthorHeaderAvatar, extAuthorAvatar, Style.cardTemplate ? Style.cardTemplate.Avatar.texture as Texture2D : null);
                ax += avatarSize + 12f;
                extAuthorHeaderTitle = PanelText(header, "Creator",
                    ExternalSourceRules.FormatAuthorHeader(extAuthorName, extAuthorSubtitle), Style.labelSize, Style.ink);
                if (Style.cardTemplate && Style.cardTemplate.Title)
                    extAuthorHeaderTitle.font = Style.cardTemplate.Title.font;
                extAuthorHeaderTitle.textWrappingMode = TextWrappingModes.NoWrap;
                extAuthorHeaderTitle.overflowMode = SafeEllipsis(extAuthorHeaderTitle.font);
                Box(extAuthorHeaderTitle.rectTransform, ax, row2Y, Mathf.Max(120f, r2Right - ax - 12f), height);
                return;
            }
            if (IsShortFeed)
            {
                At(header, "直接播放", PlayVisibleShort, r2Right - 128f, row2Y, 128f, height);
                r2Right -= 140f;
                At(header, "五列", () => SelectShortColumns(5), r2Right - 88f, row2Y, 88f, height, ShortColumns == 5);
                r2Right -= 100f;
                At(header, "双列", () => SelectShortColumns(2), r2Right - 88f, row2Y, 88f, height, ShortColumns == 2);
                r2Right -= 100f;
            }
            if (extChannels.Count > 0)
            {
                float moreReserve = 96f + 12f;
                int shown = 0;
                for (int i = 0; i < extChannels.Count; i++)
                {
                    var ch = extChannels[i];
                    string lbl = ch.DisplayName;
                    float w = Mathf.Clamp(lbl.Length * Style.labelSize + 28f, 76f, 160f);
                    bool needMore = i < extChannels.Count - 1 && r2Left + w + moreReserve > r2Right;
                    if (needMore || r2Left + w > r2Right) break;
                    string captured = ch.Id;
                    At(header, lbl, () => SelectExternalChannel(captured), r2Left, row2Y, w, height, captured == extChannelId);
                    r2Left += w + 12f;
                    shown++;
                }
                if (shown < extChannels.Count)
                {
                    var opts = extChannels.Select(c => (c.Id, c.DisplayName)).ToArray();
                    At(header, "更多", () => Choose("选择频道", opts, extChannelId, id => { ClosePopup(); SelectExternalChannel(id); }), r2Left, row2Y, 96f, height);
                }
            }
            else if (ep != null)
            {
                string kindLbl = ep.Kind == ExternalEndpointKind.LocalBoundService ? "本机插件 APK" : ep.Origin;
                var sub = PanelText(header, "ExtInfo", $"{kindLbl} · {ep.Dialect}", Style.smallSize, Style.muted);
                Box(sub.rectTransform, r2Left, row2Y, Mathf.Max(100f, r2Right - r2Left), height);
            }
        }

        int FirstVisibleShort() => State.Items.Count > 0 ? layout.FirstVisible(Offset - GridTopInset, State.Items.Count) : 0;

        void SelectShortColumns(int columns)
        {
            if (!IsShortFeed || ShortColumns == columns) return;
            int anchor = FirstVisibleShort();
            shortColumns = columns;
            if (!Network.ExternalSources.IsPreview)
            {
                PlayerPrefs.SetInt(ShortColumnsKey, columns);
                PlayerPrefs.Save();
            }
            ConfigureBrowserCells();
            DrawGrid(true, anchor);
            Clear(header);
            BuildToolbar();
        }

        void PlayVisibleShort()
        {
            if (!IsShortFeed && !DouyinLayout) return;
            for (int i = FirstVisibleShort(); i < State.Items.Count; i++)
            {
                var card = State.Items[i];
                if (card.ExternalAuthorChannel != null || Network.ExternalClient.GetMeta(card)?.IsLive == true) continue;
                OpenExternalMedia(card, hideControls: true);
                return;
            }
            Feedback(State.Loading ? "正在加载推荐视频，请稍后再试" : "当前没有可连播的视频");
        }

        void SelectExternalMode(string modeId)
        {
            if (string.IsNullOrEmpty(modeId)) return;
            string epId = Network.ExternalSources.ActiveEndpoint?.Id ?? "";
            if (!string.IsNullOrEmpty(epId))
                Network.ExternalSources.SetSavedMode(epId, modeId);
            if (!extFavMode && modeId == extModeId) return;
            extFavMode = false;
            ResetExternalFilters();
            extModeId = modeId;
            extChannelId = "";
            extChannels.Clear();
            extChannelsLoaded = false;
            State.Search = "";
            State.Invalidate();
            Show();
        }

        void SelectExternalChannel(string channelId)
        {
            if (!extFavMode && channelId == extChannelId)
            {
                if (!State.Loading && extAuthorChannel.Length == 0)
                    RefreshExternal(forceMetadata: false);
                return;
            }
            extFavMode = false;
            ResetExternalFilters();
            extChannelId = channelId ?? "";
            State.Invalidate();
            Show();
        }

        void RefreshExternal(bool forceMetadata)
        {
            if (forceMetadata && !extFavMode)
            {
                Network.ExternalSources.RefreshLocalProviders(notify: false);
                extModesLoaded = false;
                extChannelsLoaded = false;
                extChannels.Clear();
                Network.ExternalClient.ClearCache();
            }
            State.Invalidate();
            Show();
        }

        void OpenExternalEndpointMenu()
        {
            var store = Network.ExternalSources;
            var eps = store.Endpoints;
            float panelW = Style.panel.x - 2f * Style.inset;
            float h = 156f + Mathf.Max(1, eps.Count) * 64f;
            var panel = Popup("第三方媒体源", h);
            var title = PanelText(panel, "Title", "第三方媒体源（外部服务的安装与更新由用户自行管理）", Style.labelSize, Style.ink);
            Box(title.rectTransform, 24f, 14f, panelW - 180f, 48f);

            float y = 78f;
            var active = store.ActiveEndpoint;
            void Move(string id, int step)
            {
                store.MoveEndpoint(id, step);
                OpenExternalEndpointMenu();
            }
            for (int i = 0; i < eps.Count; i++)
            {
                var ep = eps[i];
                bool isCur = active != null && ep.Id == active.Id;
                string tag = ep.Kind == ExternalEndpointKind.LocalBoundService
                    ? $"[本机插件] {ep.Name}  ({ep.PackageName})"
                    : $"[远程服务] {ep.Name}  ({ep.Origin})";
                string capturedId = ep.Id;
                var btn = At(panel, tag, () =>
                {
                    ClosePopup();
                    store.SelectEndpoint(capturedId);
                }, 24f, y, panelW - (eps.Count > 1 ? 264f : 48f), 52f, isCur);
                var lbl = btn.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.alignment = TextAlignmentOptions.MidlineLeft;
                if (i > 0) At(panel, "上移", () => Move(capturedId, -1), panelW - 228f, y, 96f, 52f);
                if (i + 1 < eps.Count) At(panel, "下移", () => Move(capturedId, 1), panelW - 120f, y, 96f, 52f);
                y += 64f;
            }

            float footY = h - 70f;
            At(panel, "重新扫描本机插件", () =>
            {
                ClosePopup();
                store.RefreshLocalProviders(notify: true);
                Feedback($"已扫描，当前共 {store.Endpoints.Count} 个可用外部源");
            }, 24f, footY, 210f, 48f);

            if (store.HasRemoteEndpoint)
            {
                At(panel, "移除远程配置", () =>
                {
                    ClosePopup();
                    Confirm("移除已同步的远程外部媒体源及本地加密凭据？\n（可在桌面端「设置 → 高级选项」随时重新同步）", () =>
                    {
                        store.ClearRemote();
                        Feedback("已移除远程外部源");
                    });
                }, 250f, footY, 176f, 48f);
            }

            if (extAllModes.Count > 1)
            {
                float modeBtnX = store.HasRemoteEndpoint ? 442f : 250f;
                At(panel, "排序与显隐子源", () => OpenExternalModeMenu(), modeBtnX, footY, 190f, 48f);
            }
        }

        void OpenExternalModeMenu(float scrollY = 0f)
        {
            if (extAllModes.Count == 0) return;
            var store = Network.ExternalSources;
            string epId = store.ActiveEndpoint?.Id ?? "";
            var hiddenSet = store.GetHiddenModes(epId);
            bool hasCustomOrder = !string.IsNullOrEmpty(epId) && store.HasSavedModeOrder(epId);
            bool hasHidden = hiddenSet.Count > 0;
            bool hasCustom = hasCustomOrder || hasHidden;
            float panelW = Style.panel.x - 2f * Style.inset;
            const float rowPitch = 62f;

            var visibleList = new List<ExternalModeInfo>(extModes);
            var hiddenList = new List<ExternalModeInfo>();
            for (int i = 0; i < extAllModes.Count; i++)
            {
                var m = extAllModes[i];
                if (m != null && !visibleList.Exists(v => v.Id == m.Id))
                    hiddenList.Add(m);
            }

            int totalRows = Mathf.Max(1, visibleList.Count + hiddenList.Count);
            float contentH = totalRows * rowPitch;
            float footH = hasCustom ? 74f : 20f;
            float maxH = Mathf.Max(260f, Style.panel.y - 36f);
            float h = Mathf.Min(maxH, 92f + contentH + footH);
            float vpH = Mathf.Max(rowPitch, h - 84f - footH);

            var panel = Popup("选择、排序与显隐子源", h);
            var title = PanelText(panel, "Title", "选择来源（支持置顶、上移、下移、隐藏不常用子源并记住上次选择）", Style.labelSize, Style.ink);
            Box(title.rectTransform, 24f, 14f, panelW - 180f, 48f);

            var vp = Rect(panel, "ModeListViewport");
            Box(vp, 24f, 76f, panelW - 48f, vpH);
            Surface(vp, Color.clear, true);
            vp.gameObject.AddComponent<RectMask2D>().softness = new Vector2Int(0, 8);
            var scroll = vp.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.viewport = vp;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 36f;

            var content = Rect(vp, "ModeListContent");
            content.anchorMin = new Vector2(0f, 1f);
            content.anchorMax = content.pivot = new Vector2(1f, 1f);
            content.sizeDelta = new Vector2(0f, contentH);
            scroll.content = content;

            float rowW = panelW - 48f;
            bool multiAll = extAllModes.Count > 1;
            float labelW = multiAll ? Mathf.Max(220f, rowW - 416f) : rowW;

            void MoveVisible(string modeId, int targetVisIdx)
            {
                if (string.IsNullOrEmpty(epId) || visibleList.Count <= 1) return;
                float currentScroll = scroll && scroll.content ? scroll.content.anchoredPosition.y : 0f;
                int from = visibleList.FindIndex(m => m.Id == modeId);
                int to = Mathf.Clamp(targetVisIdx, 0, visibleList.Count - 1);
                if (from < 0 || from == to) return;
                var moved = visibleList[from];
                visibleList.RemoveAt(from);
                visibleList.Insert(to, moved);
                extAllModes.Clear();
                extAllModes.AddRange(visibleList);
                extAllModes.AddRange(hiddenList);
                store.SaveExplicitModeOrder(epId, extAllModes);
                SyncVisibleExternalModes(epId);
                if (visible && InExternalSource && header)
                {
                    Clear(header);
                    BuildToolbar();
                }
                OpenExternalModeMenu(currentScroll);
            }

            void ToggleHide(string modeId, bool hide)
            {
                if (string.IsNullOrEmpty(epId)) return;
                if (hide && visibleList.Count <= 1)
                {
                    Feedback("至少需要保留 1 个显示的子源");
                    return;
                }
                float currentScroll = scroll && scroll.content ? scroll.content.anchoredPosition.y : 0f;
                if (!store.SetModeHidden(epId, modeId, hide)) return;
                SyncVisibleExternalModes(epId);
                bool switchedActive = false;
                if (hide && modeId == extModeId && extModes.Count > 0)
                {
                    extModeId = extModes[0].Id;
                    store.SetSavedMode(epId, extModeId);
                    ResetExternalFilters();
                    extChannelId = "";
                    extChannels.Clear();
                    extChannelsLoaded = false;
                    State.Search = "";
                    State.Invalidate();
                    switchedActive = true;
                }
                if (visible && InExternalSource)
                {
                    if (switchedActive) Show();
                    else if (header) { Clear(header); BuildToolbar(); }
                }
                OpenExternalModeMenu(currentScroll);
            }

            int rowIdx = 0;
            for (int i = 0; i < visibleList.Count; i++)
            {
                var m = visibleList[i];
                bool isCur = m.Id == extModeId;
                float y = rowIdx * rowPitch;
                rowIdx++;
                string capturedId = m.Id;
                int capturedIdx = i;
                var btn = At(content, m.DisplayName, () =>
                {
                    ClosePopup();
                    SelectExternalMode(capturedId);
                }, 0f, y, labelW, 52f, isCur);
                var lbl = btn.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.alignment = TextAlignmentOptions.MidlineLeft;
                if (multiAll)
                {
                    if (i > 0)
                    {
                        var topBtn = At(content, "置顶", () => MoveVisible(capturedId, 0), rowW - 404f, y, 90f, 52f);
                        topBtn.name = "置顶_" + capturedId;
                        var upBtn = At(content, "上移", () => MoveVisible(capturedId, capturedIdx - 1), rowW - 304f, y, 90f, 52f);
                        upBtn.name = "上移_" + capturedId;
                    }
                    if (i + 1 < visibleList.Count)
                    {
                        var downBtn = At(content, "下移", () => MoveVisible(capturedId, capturedIdx + 1), rowW - 204f, y, 90f, 52f);
                        downBtn.name = "下移_" + capturedId;
                    }
                    if (visibleList.Count > 1)
                    {
                        var hideBtn = At(content, "隐藏", () => ToggleHide(capturedId, true), rowW - 100f, y, 96f, 52f);
                        hideBtn.name = "隐藏_" + capturedId;
                    }
                }
            }

            for (int i = 0; i < hiddenList.Count; i++)
            {
                var m = hiddenList[i];
                float y = rowIdx * rowPitch;
                rowIdx++;
                string capturedId = m.Id;
                var btn = At(content, $"{m.DisplayName}  （已隐藏）", () =>
                {
                    store.SetModeHidden(epId, capturedId, false);
                    SyncVisibleExternalModes(epId);
                    ClosePopup();
                    SelectExternalMode(capturedId);
                }, 0f, y, labelW, 52f, false);
                var lbl = btn.GetComponentInChildren<TMP_Text>(true);
                if (lbl)
                {
                    lbl.alignment = TextAlignmentOptions.MidlineLeft;
                    lbl.color = Style.muted;
                }
                var showBtn = At(content, "显示", () => ToggleHide(capturedId, false), rowW - 100f, y, 96f, 52f, true);
                showBtn.name = "显示_" + capturedId;
            }

            float maxScroll = Mathf.Max(0f, contentH - vpH);
            content.anchoredPosition = new Vector2(0f, Mathf.Clamp(scrollY, 0f, maxScroll));

            if (hasCustom)
            {
                At(panel, "恢复默认顺序与显示", () =>
                {
                    store.ClearModeOrder(epId);
                    store.ClearHiddenModes(epId);
                    ClosePopup();
                    RefreshExternal(forceMetadata: true);
                    Feedback("已恢复该插件默认子源顺序与显示");
                }, 24f, h - 62f, 224f, 48f);
            }
        }

        void OpenExternalSubSiteMenu(float scrollY = 0f)
        {
            var siteGroup = CurrentExternalSiteFilterGroup();
            if (siteGroup == null || siteGroup.Options.Count == 0) return;
            var store = Network.ExternalSources;
            string epId = store.ActiveEndpoint?.Id ?? "";
            string scope = ExternalSiteScopeKey(epId, extModeId);
            bool hasCustomOrder = !string.IsNullOrEmpty(scope) && store.HasSavedScopedOrder(scope);

            float panelW = Style.panel.x - 2f * Style.inset;
            const float rowPitch = 62f;
            float contentH = Mathf.Max(1, siteGroup.Options.Count) * rowPitch;
            float footH = hasCustomOrder ? 74f : 20f;
            float maxH = Mathf.Max(260f, Style.panel.y - 36f);
            float h = Mathf.Min(maxH, 92f + contentH + footH);
            float vpH = Mathf.Max(rowPitch, h - 84f - footH);

            var panel = Popup("选择与排序子站点", h);
            var title = PanelText(panel, "Title", "选择片库子站点（支持本地置顶、上移、下移并记住上次选择）", Style.labelSize, Style.ink);
            Box(title.rectTransform, 24f, 14f, panelW - 180f, 48f);

            var vp = Rect(panel, "SiteListViewport");
            Box(vp, 24f, 76f, panelW - 48f, vpH);
            Surface(vp, Color.clear, true);
            vp.gameObject.AddComponent<RectMask2D>().softness = new Vector2Int(0, 8);
            var scroll = vp.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.viewport = vp;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 36f;

            var content = Rect(vp, "SiteListContent");
            content.anchorMin = new Vector2(0f, 1f);
            content.anchorMax = content.pivot = new Vector2(1f, 1f);
            content.sizeDelta = new Vector2(0f, contentH);
            scroll.content = content;

            float rowW = panelW - 48f;
            bool multi = siteGroup.Options.Count > 1;
            float labelW = multi ? Mathf.Max(220f, rowW - 316f) : rowW;
            string activeSiteId = extSelections.TryGetValue(siteGroup.Key, out string sid) &&
                                  siteGroup.Options.Exists(o => o.id == sid)
                ? sid : siteGroup.Options[0].id;

            void MoveSite(string siteId, int targetIdx)
            {
                if (string.IsNullOrEmpty(scope)) return;
                float currentScroll = scroll && scroll.content ? scroll.content.anchoredPosition.y : 0f;
                var currentIds = siteGroup.Options.Select(o => o.id).ToList();
                if (!store.MoveScopedId(scope, currentIds, siteId, targetIdx, out _)) return;
                ApplyExternalSiteOrder(epId, extModeId, siteGroup);
                if (visible && InExternalSource && header)
                {
                    Clear(header);
                    BuildToolbar();
                }
                OpenExternalSubSiteMenu(currentScroll);
            }

            for (int i = 0; i < siteGroup.Options.Count; i++)
            {
                var opt = siteGroup.Options[i];
                bool isCur = opt.id == activeSiteId;
                float y = i * rowPitch;
                string capturedId = opt.id;
                int capturedIdx = i;
                var btn = At(content, opt.label, () => SelectExternalFilter(siteGroup.Key, capturedId), 0f, y, labelW, 52f, isCur);
                var lbl = btn.GetComponentInChildren<TMP_Text>(true);
                if (lbl) lbl.alignment = TextAlignmentOptions.MidlineLeft;
                if (multi)
                {
                    if (i > 0)
                    {
                        At(content, "置顶", () => MoveSite(capturedId, 0), rowW - 304f, y, 92f, 52f).name = "置顶站点_" + capturedId;
                        At(content, "上移", () => MoveSite(capturedId, capturedIdx - 1), rowW - 200f, y, 92f, 52f).name = "上移站点_" + capturedId;
                    }
                    if (i + 1 < siteGroup.Options.Count)
                    {
                        At(content, "下移", () => MoveSite(capturedId, capturedIdx + 1), rowW - 96f, y, 92f, 52f).name = "下移站点_" + capturedId;
                    }
                }
            }

            float maxScroll = Mathf.Max(0f, contentH - vpH);
            content.anchoredPosition = new Vector2(0f, Mathf.Clamp(scrollY, 0f, maxScroll));

            if (hasCustomOrder)
            {
                At(panel, "恢复默认顺序", () =>
                {
                    store.ClearScopedOrder(scope);
                    ClosePopup();
                    State.Invalidate();
                    Show();
                    Feedback("已恢复默认子站点顺序");
                }, 24f, h - 62f, 196f, 48f);
            }
        }

        IEnumerator BrowseExternal(CatalogBrowseState state, string cursor, Action<CatalogPage> done)
        {
            var client = Network.ExternalClient;
            int version = state.Version;
            bool appending = !string.IsNullOrEmpty(cursor);
            bool needToolbarRebuild = false;

            if (extFavMode)
            {
                string favQuery = (state.Search ?? "").Trim();
                var previewItems = CollectExternalFavorites(favQuery);
                if (NeedsActiveLocalEndpointBindForFavorites(previewItems))
                {
                    yield return client.EnsureReady((_, _) => { });
                    if (state.Version != version) yield break;
                    previewItems = CollectExternalFavorites(favQuery);
                }
                var favPage = new CatalogPage();
                if (previewItems != null) favPage.Items.AddRange(previewItems);
                done?.Invoke(favPage);
                yield break;
            }

            Func<bool> isCancelled = () => state.Version != version;
            if (!extModesLoaded)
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
                extAllModes.Clear();
                if (modes != null) extAllModes.AddRange(modes);
                string epId = Network.ExternalSources.ActiveEndpoint?.Id ?? "";
                Network.ExternalSources.ApplyModeOrder(epId, extAllModes);
                SyncVisibleExternalModes(epId);
                extModesLoaded = true;
                if (extModes.Count == 0)
                {
                    done?.Invoke(new CatalogPage { Message = "该外部源未返回可用的视频模式" });
                    yield break;
                }
                string resolvedMode = ExternalSourceRules.ResolveActiveModeId(
                    extModes.Select(m => m.Id).ToList(),
                    extModeId,
                    Network.ExternalSources.GetSavedMode(epId));
                if (resolvedMode != extModeId)
                {
                    extModeId = resolvedMode;
                    extChannelId = "";
                    extChannels.Clear();
                    extChannelsLoaded = false;
                }
                needToolbarRebuild = true;
                if (visible && InExternalSource && !appending && header && !popover)
                {
                    ConfigureBrowserCells();
                    RebuildToolbarOrDefer();
                    needToolbarRebuild = false;
                }
            }

            string query = (state.Search ?? "").Trim();
            if (!string.IsNullOrEmpty(query))
            {
                CatalogPage sp = null;
                yield return client.Search(extModeId, query, cursor, p => sp = p, isCancelled: isCancelled);
                if (state.Version != version) yield break;
                if (needToolbarRebuild && visible && InExternalSource && header && !popover)
                {
                    ConfigureBrowserCells();
                    RebuildToolbarOrDefer();
                }
                done?.Invoke(sp ?? new CatalogPage { Message = "搜索失败" });
                yield break;
            }

            if (!extChannelsLoaded && !appending)
            {
                List<ExternalChannelTab> chs = null;
                string cErr = "";
                yield return client.FetchChannels(extModeId, forceRefresh: false, (list, e) => { chs = list; cErr = e; }, isCancelled: isCancelled);
                if (state.Version != version) yield break;
                if (!string.IsNullOrEmpty(cErr))
                {
                    done?.Invoke(new CatalogPage { Message = cErr });
                    yield break;
                }
                extChannels.Clear();
                if (string.IsNullOrEmpty(cErr) && chs != null)
                {
                    extChannels.AddRange(chs);
                    if (extChannels.Count > 0 && !extChannels.Any(c => c.Id == extChannelId))
                    {
                        if (extAuthorChannel.Length == 0) ResetExternalFilters();
                        else { extSelections.Clear(); extFilters.Clear(); }
                        extChannelId = extChannels[0].Id;
                    }
                }
                extChannelsLoaded = true;
                needToolbarRebuild = true;
                if (visible && InExternalSource && header && !popover)
                {
#if ABPLAYER_PICO
                    if (ConfigureDouyinLayout()) ConfigureBrowserCells();
#endif
                    RebuildToolbarOrDefer();
                    needToolbarRebuild = false;
                }
            }

            CatalogPage fp = null;
            List<ExternalFilterGroup> filters = null;
            ExternalAuthorProfile authorProfile = null;
            bool author = extAuthorChannel.Length > 0;
            yield return client.FetchFeed(extModeId, author ? extAuthorChannel : extChannelId, cursor,
                author ? null : extSelections, (p, groups) => { fp = p; filters = groups; },
                author ? (Action<ExternalAuthorProfile>)(prof => authorProfile = prof) : null,
                isCancelled: isCancelled);
            if (state.Version != version) yield break;
            if (author && authorProfile != null)
            {
                if (!string.IsNullOrEmpty(authorProfile.Name)) extAuthorName = authorProfile.Name;
                if (!string.IsNullOrEmpty(authorProfile.Avatar)) extAuthorAvatar = authorProfile.Avatar;
                string summary = !string.IsNullOrEmpty(authorProfile.Subtitle) ? authorProfile.Subtitle : authorProfile.Signature;
                if (!string.IsNullOrEmpty(summary)) extAuthorSubtitle = summary;
                if (fp != null && !string.IsNullOrEmpty(extAuthorAvatar))
                {
                    for (int i = 0; i < fp.Items.Count; i++)
                        if (fp.Items[i] != null && string.IsNullOrEmpty(fp.Items[i].Avatar))
                            fp.Items[i].Avatar = extAuthorAvatar;
                }
                if (visible && InExternalAuthorSpace && !popover)
                    UpdateExternalAuthorToolbarHeader();
            }
            if (!appending && !author && filters != null)
            {
                string epId = Network.ExternalSources.ActiveEndpoint?.Id ?? "";
                var siteGrp = filters.Find(g => string.Equals(g.Key, "site", StringComparison.OrdinalIgnoreCase));
                if (siteGrp != null)
                {
                    ApplyExternalSiteOrder(epId, extModeId, siteGrp);
                    if (!extSelections.ContainsKey("site"))
                    {
                        string savedSite = Network.ExternalSources.GetSavedScopedSelection(ExternalSiteScopeKey(epId, extModeId));
                        if (!string.IsNullOrEmpty(savedSite) && siteGrp.Options.Exists(o => o.id == savedSite))
                            extSelections["site"] = savedSite;
                    }
                }
                needToolbarRebuild |= filters.Count > 0 || extFilters.Count > 0;
                extFilters = filters;
                foreach (string key in extSelections.Keys.ToArray())
                    if (!filters.Exists(g => g.Key == key && g.Options.Exists(o => o.id == extSelections[key])))
                        extSelections.Remove(key);
            }
            if (!appending && fp != null && string.IsNullOrEmpty(fp.Message) && fp.Items.Count == 0 && string.IsNullOrEmpty(fp.Next))
            {
                var mode = CurrentExternalMode();
                if (mode != null && !mode.SignedIn && (mode.NeedsLogin || CurrentExternalChannel()?.Kind == "mine"))
                    fp.Message = "当前模式需要登录，请点击右上角登录按钮";
            }
            if (visible && InExternalSource && !appending && header && !popover && needToolbarRebuild)
            {
                RebuildToolbarOrDefer();
            }
            done?.Invoke(fp ?? new CatalogPage { Message = "加载失败" });
        }

        internal bool RequestMoreExternal(CatalogBrowseState state)
        {
            if (!InExternalSource || state != State || string.IsNullOrEmpty(state.Next)) return false;
            if (state.Loading) return true; // Join a request started by the grid.
            if (Time.unscaledTime < state.NextAppendRetryAt) return false;
            Fetch(true);
            return true;
        }

        void ShowUnavailableExternalFavoritePopup(CatalogMedia media, string reason)
        {
            if (media == null) return;
            string title = string.IsNullOrWhiteSpace(media.Title) ? "第三方源视频" : media.Title;
            var panel = Popup(title, 224f);
            float innerW = panel.rect.width - 48f;
            var heading = PanelText(panel, "Title", title, Style.headingSize, Style.ink);
            heading.font = Style.cardTemplate.Title.font;
            Box(heading.rectTransform, 24f, 14f, innerW - 140f, 48f);

            string detailMsg = string.IsNullOrWhiteSpace(reason) ? "当前无法打开该第三方源视频。" : $"无法打开该视频：{reason}";
            var tip = PanelText(panel, "Reason", detailMsg, Style.labelSize, Style.muted);
            tip.textWrappingMode = TextWrappingModes.Normal;
            Box(tip.rectTransform, 24f, 70f, innerW, 64f);

            At(panel, "重试", () =>
            {
                ClosePopup();
                OpenExternalMedia(media);
            }, 24f, 152f, 132f, 48f, true);

            if (Repository.IsFavorite(media))
            {
                At(panel, "移除本地收藏", () =>
                {
                    Repository.Favorite(media, false, Feedback);
                    ClosePopup();
                }, 170f, 152f, 176f, 48f);
            }
        }

        void OpenExternalMedia(CatalogMedia media, bool hideControls = false)
        {
            if (media == null) return;
            var store = Network.ExternalSources;
            if (!store.HasAnyEndpoint)
            {
                if (Repository.IsFavorite(media))
                    ShowUnavailableExternalFavoritePopup(media, "未检测到已安装或已配置的第三方媒体源插件");
                else
                    Feedback("未配置或未发现外部媒体源");
                return;
            }
            if (!string.IsNullOrEmpty(media.ExternalEndpointId))
            {
                var targetEp = store.FindById(media.ExternalEndpointId);
                if (targetEp == null)
                {
                    string epTitle = string.IsNullOrEmpty(media.ExternalEndpointName) ? media.ExternalEndpointId : media.ExternalEndpointName;
                    ShowUnavailableExternalFavoritePopup(media, $"未找到所属插件「{epTitle}」（可能已卸载或移除）");
                    return;
                }
                if (store.ActiveEndpoint != targetEp)
                    store.SelectEndpoint(targetEp.Id);
            }
            if (!string.IsNullOrEmpty(media.ExternalAuthorChannel))
            {
                OpenExternalAuthor(media);
                return;
            }
            var meta = Network.ExternalClient.GetMeta(media);
            bool parsedOk = ExternalSourceRules.TryParseItemUri(media.Uri, out var parsedMode, out var parsedItem, out _, out int parsedEpIdx);
            if (meta == null && parsedOk && parsedEpIdx < 0 && media.ExternalTotalEpisodes > 1)
            {
                meta = new ExternalItemMeta
                {
                    ModeId = parsedMode,
                    ItemId = parsedItem,
                    ExtraJson = !string.IsNullOrEmpty(media.ExternalCardExtraJson)
                        ? media.ExternalCardExtraJson
                        : (media.ExternalExtraJson ?? ""),
                    TotalEpisodes = media.ExternalTotalEpisodes
                };
            }
            var mode = InExternalSource && !extFavMode ? CurrentExternalMode() : FindExternalMode(parsedOk ? parsedMode : media.ExternalModeId);
            var ch = InExternalSource && !extFavMode ? CurrentExternalChannel() : null;
            bool isShortFeed = IsShortFeed;
            bool openDetail = meta != null && !meta.IsLive && !isShortFeed && parsedEpIdx < 0 &&
                              (meta.TotalEpisodes > 1 || meta.Episode > 0 ||
                               (mode != null && mode.HasCapability("short_drama")) ||
                               (mode != null && mode.Group == "vod_drama"));
            if (!openDetail)
            {
                bool liveChannel = InExternalSource && !extFavMode && string.IsNullOrEmpty(State.Search) &&
                    string.Equals(ch?.Kind, "live", StringComparison.OrdinalIgnoreCase);
                bool canAppend = InExternalSource && !extFavMode && !liveChannel && meta?.IsLive != true &&
                    !string.IsNullOrEmpty(State.Next);
                PlayerApp.GetVideoPlayerManager().PlaySingleMedia(
                    media, null, force2D: false, part: -1, playlist: State?.Items,
                    browseState: canAppend ? State : null,
                    hideControls: hideControls || (DouyinLayout && meta?.IsLive != true && !liveChannel));
                return;
            }
            var panel = Popup(media.Title, 140f);
            // Popup closes the previous panel and invalidates its detail request.
            int ver = extDetailRequestVersion;
            var loading = PanelText(panel, "Loading", $"正在读取「{media.Title}」选集…", Style.labelSize, Style.muted);
            Box(loading.rectTransform, 24f, 20f, panel.rect.width - 180f, 50f);
            StartCoroutine(LoadExternalDetailRoutine(media, meta, ver));
        }

        IEnumerator LoadExternalDetailRoutine(CatalogMedia media, ExternalItemMeta meta, int ver)
        {
            ExternalDetailInfo detail = null;
            string err = "";
            yield return Network.ExternalClient.FetchDetail(meta.ModeId, meta.ItemId, meta.ExtraJson, (d, e) => { detail = d; err = e; });
            if (ver != extDetailRequestVersion) yield break;
            if (!string.IsNullOrEmpty(err) || detail == null || detail.Routes.Count == 0)
            {
                if (Repository.IsFavorite(media))
                {
                    ShowUnavailableExternalFavoritePopup(media, string.IsNullOrEmpty(err) ? "选集列表为空或加载失败" : err);
                    yield break;
                }
                ClosePopup();
                if (!string.IsNullOrEmpty(err)) Feedback(err);
                PlayerApp.GetVideoPlayerManager().PlaySingleMedia(media, null, force2D: false, part: -1, playlist: State?.Items);
                yield break;
            }
            extDetailRouteIndex = 0;
            if (!string.IsNullOrEmpty(detail.ResumeRouteId))
            {
                int ri = detail.Routes.FindIndex(r => r.Id == detail.ResumeRouteId);
                if (ri >= 0) extDetailRouteIndex = ri;
            }
            extDetailPage = Mathf.Max(0, detail.ResumeEpisodeIndex / 32);
            RenderExternalDetailPopup(detail, media.Title, media);
        }

        void RenderExternalDetailPopup(ExternalDetailInfo detail, string fallbackTitle, CatalogMedia sourceMedia = null)
        {
            const int perPage = 32;
            const int cols = 8;
            extDetailRouteIndex = Mathf.Clamp(extDetailRouteIndex, 0, Mathf.Max(0, detail.Routes.Count - 1));
            var route = detail.Routes[extDetailRouteIndex];
            int totalEps = route.Episodes.Count;
            int totalPages = Mathf.Max(1, Mathf.CeilToInt(totalEps / (float)perPage));
            extDetailPage = Mathf.Clamp(extDetailPage, 0, totalPages - 1);
            int start = extDetailPage * perPage;
            int count = Mathf.Min(perPage, totalEps - start);
            int rows = Mathf.Max(1, Mathf.CeilToInt(count / (float)cols));

            bool hasRoutes = detail.Routes.Count > 1;
            bool hasDesc = !string.IsNullOrEmpty(detail.Description);
            float y = 78f;
            float descH = hasDesc ? 58f : 0f;
            float routeH = hasRoutes ? 54f : 0f;
            float gridH = rows * 56f;
            float footH = 68f;
            float totalH = y + descH + routeH + gridH + footH + 16f;

            var panel = Popup(detail.Title, totalH);
            float innerW = panel.rect.width - 48f;
            string heading = !string.IsNullOrEmpty(detail.Title) ? detail.Title : fallbackTitle;
            var metaParts = new List<string>();
            if (!string.IsNullOrEmpty(detail.Year)) metaParts.Add(detail.Year);
            if (!string.IsNullOrEmpty(detail.Area)) metaParts.Add(detail.Area);
            metaParts.Add($"共 {totalEps} 集");
            var t = PanelText(panel, "Title", $"{heading}   ·   {string.Join(" · ", metaParts)}", Style.headingSize, Style.ink);
            t.font = Style.cardTemplate.Title.font;
            Box(t.rectTransform, 24f, 12f, innerW - 140f, 52f);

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
                    string rName = detail.Routes[r].Name;
                    float rw = Mathf.Clamp(rName.Length * Style.smallSize + 28f, 84f, 180f);
                    if (rx + rw > panel.rect.width - 24f) break;
                    At(panel, rName, () => { extDetailRouteIndex = idx; extDetailPage = 0; RenderExternalDetailPopup(detail, fallbackTitle, sourceMedia); }, rx, y, rw, 42f, r == extDetailRouteIndex);
                    rx += rw + 10f;
                }
                y += routeH;
            }

            float cellPitch = innerW / cols;
            float cellW = cellPitch - 12f;
            int resumeIdx = Mathf.Clamp(detail.ResumeEpisodeIndex, 0, Math.Max(0, totalEps - 1));
            for (int i = 0; i < count; i++)
            {
                int epIdx = start + i;
                var ep = route.Episodes[epIdx];
                string lbl = ep.DisplayName;
                if (lbl.Length > 10) lbl = lbl.Substring(0, 10);
                int capturedIdx = epIdx;
                At(panel, lbl, () => PlayExternalEpisode(detail, route, capturedIdx, sourceMedia),
                    24f + (i % cols) * cellPitch, y + (i / cols) * 56f, cellW, 44f, epIdx == resumeIdx);
            }

            float footY = totalH - 66f;
            string playLbl = resumeIdx > 0 ? $"续播 {route.Episodes[resumeIdx].DisplayName}" : "从第 1 集播放";
            At(panel, playLbl, () => PlayExternalEpisode(detail, route, resumeIdx, sourceMedia), 24f, footY, 200f, 48f, true);

            var activeEp = Network.ExternalSources.ActiveEndpoint;
            string seriesExtra = !string.IsNullOrEmpty(detail.ExtraJson)
                ? detail.ExtraJson
                : (!string.IsNullOrEmpty(sourceMedia?.ExternalCardExtraJson)
                    ? sourceMedia.ExternalCardExtraJson
                    : (sourceMedia?.ExternalExtraJson ?? ""));
            var seriesFavMedia = new CatalogMedia
            {
                Source = ExternalSourceRules.SourceId,
                Uri = ExternalSourceRules.BuildItemUri(detail.ModeId, detail.ItemId),
                ExternalEndpointId = sourceMedia?.ExternalEndpointId ?? activeEp?.Id,
                ExternalEndpointName = sourceMedia?.ExternalEndpointName ?? activeEp?.Name,
                ExternalModeId = detail.ModeId,
                ExternalCardExtraJson = seriesExtra,
                ExternalExtraJson = seriesExtra,
                ExternalTotalEpisodes = totalEps,
                ExternalCoverAspect = sourceMedia?.ExternalCoverAspect ?? 0f,
                ExternalAuthorId = sourceMedia?.ExternalAuthorId,
                ExternalRawAuthor = !string.IsNullOrEmpty(detail.Author) ? detail.Author : sourceMedia?.ExternalRawAuthor,
                Title = heading,
                Author = !string.IsNullOrEmpty(detail.Author) ? $"{detail.Author} · {totalEps}集" : $"共 {totalEps} 集",
                Cover = !string.IsNullOrEmpty(detail.Cover) ? detail.Cover : (sourceMedia?.Cover ?? ""),
                Avatar = sourceMedia?.Avatar ?? "",
                Layout = "mono",
                Projection = "flat"
            };
            bool seriesIsFav = Repository.IsFavorite(seriesFavMedia);
            At(panel, seriesIsFav ? "已机内收藏" : "机内收藏", () =>
            {
                ToggleFavorite(seriesFavMedia, Feedback);
                RenderExternalDetailPopup(detail, fallbackTitle, sourceMedia ?? seriesFavMedia);
            }, 236f, footY, 148f, 48f, seriesIsFav);

            if (totalPages > 1)
            {
                if (extDetailPage > 0)
                    At(panel, "上一批", () => { extDetailPage--; RenderExternalDetailPopup(detail, fallbackTitle, sourceMedia); }, panel.rect.width - 372f, footY, 112f, 48f);
                var pg = PanelText(panel, "EpPage", $"{start + 1}-{start + count} / {totalEps}", Style.smallSize, Style.muted, true);
                Box(pg.rectTransform, panel.rect.width - 256f, footY, 116f, 48f);
                if (extDetailPage + 1 < totalPages)
                    At(panel, "下一批", () => { extDetailPage++; RenderExternalDetailPopup(detail, fallbackTitle, sourceMedia); }, panel.rect.width - 136f, footY, 112f, 48f);
            }
        }

        void PlayExternalEpisode(ExternalDetailInfo detail, ExternalRouteInfo route, int startIndex, CatalogMedia sourceMedia = null)
        {
            var activeEp = Network.ExternalSources.ActiveEndpoint;
            string cardExtra = !string.IsNullOrEmpty(detail.ExtraJson)
                ? detail.ExtraJson
                : (!string.IsNullOrEmpty(sourceMedia?.ExternalCardExtraJson)
                    ? sourceMedia.ExternalCardExtraJson
                    : (sourceMedia?.ExternalExtraJson ?? ""));
            var playlist = new List<CatalogMedia>(route.Episodes.Count);
            for (int i = 0; i < route.Episodes.Count; i++)
            {
                var ep = route.Episodes[i];
                var m = new CatalogMedia
                {
                    Source = ExternalSourceRules.SourceId,
                    Uri = ExternalSourceRules.BuildItemUri(detail.ModeId, detail.ItemId, route.Id, ep.Index),
                    ExternalEndpointId = sourceMedia?.ExternalEndpointId ?? activeEp?.Id,
                    ExternalEndpointName = sourceMedia?.ExternalEndpointName ?? activeEp?.Name,
                    ExternalModeId = detail.ModeId,
                    ExternalEpisodeId = ep.Id,
                    ExternalExtraJson = ep.ExtraJson,
                    ExternalCardExtraJson = cardExtra,
                    ExternalTotalEpisodes = route.Episodes.Count,
                    ExternalCoverAspect = sourceMedia?.ExternalCoverAspect ?? 0f,
                    ExternalAuthorId = sourceMedia?.ExternalAuthorId,
                    ExternalRawAuthor = !string.IsNullOrEmpty(detail.Author) ? detail.Author : sourceMedia?.ExternalRawAuthor,
                    Title = $"{detail.Title} · {ep.DisplayName}",
                    Author = detail.Author,
                    Cover = !string.IsNullOrEmpty(detail.Cover) ? detail.Cover : (sourceMedia?.Cover ?? ""),
                    Duration = ep.DurationSec,
                    Native = false,
                    Layout = "mono",
                    Projection = "flat"
                };
                Network.ExternalClient.RegisterMeta(m, new ExternalItemMeta
                {
                    ModeId = detail.ModeId,
                    ItemId = detail.ItemId,
                    RouteId = route.Id,
                    EpisodeIndex = ep.Index,
                    EpisodeId = ep.Id,
                    ExtraJson = ep.ExtraJson
                });
                playlist.Add(m);
            }
            ClosePopup();
            int idx = Mathf.Clamp(startIndex, 0, Math.Max(0, playlist.Count - 1));
            if (playlist.Count == 0) return;
            PlayerApp.GetVideoPlayerManager().PlaySingleMedia(
                playlist[idx], null, force2D: false, part: route.Episodes[idx].Index + 1, playlist: playlist);
        }

        bool TryLaunchProviderAuth(ExternalSourceEndpoint ep, ExternalModeInfo mode)
        {
            if (Network?.ExternalSources == null || ep == null || mode == null) return false;
            if (!Network.ExternalSources.LaunchLocalAuth(ep, mode.Id)) return false;
            extPendingAuthRefresh = true;
            string actionLbl = ExternalSourceRules.ResolveModeActionLabel(mode.Id, false, true);
            string suffix = actionLbl == "登录" ? "登录页" : actionLbl;
            Feedback($"正在打开「{mode.DisplayName}」{suffix}，完成后将自动刷新…");
            return true;
        }

        void OpenExternalAuthPopup(ExternalModeInfo mode)
        {
            if (mode == null) return;
            var ep = Network?.ExternalSources?.ActiveEndpoint;
            bool canProviderAuth = CanUseProviderAuth(ep, mode);
            if (mode.SignedIn)
            {
                var panel = Popup($"{mode.DisplayName} 账号", 180f);
                string desc = string.IsNullOrEmpty(mode.Account)
                    ? $"当前外部源的「{mode.DisplayName}」处于已登录状态。"
                    : $"当前外部源的「{mode.DisplayName}」已登录：{mode.Account}";
                var infoTxt = PanelText(panel, "Info", desc, Style.labelSize, Style.ink);
                Box(infoTxt.rectTransform, 24f, 20f, panel.rect.width - 180f, 52f);
                float btnX = 24f;
                if (canProviderAuth)
                {
                    At(panel, "重新登录", () =>
                    {
                        ClosePopup();
                        if (!TryLaunchProviderAuth(ep, mode))
                            Feedback("无法打开插件登录页，请确认已安装最新插件包");
                    }, btnX, 96f, 160f, 48f);
                    btnX += 176f;
                }
                At(panel, "退出登录", () =>
                {
                    ClosePopup();
                    StartCoroutine(LogoutExternalModeRoutine(mode.Id));
                }, btnX, 96f, 160f, 48f);
                return;
            }
            if (canProviderAuth)
            {
                if (TryLaunchProviderAuth(ep, mode)) return;
                if (!mode.CanQr && !mode.HasCapability("qr_login"))
                {
                    Feedback("无法打开插件登录页，请确认已安装最新插件包");
                    return;
                }
            }
            var qrPanel = Popup($"{mode.DisplayName} 扫码登录", 420f);
            var heading = PanelText(qrPanel, "Title", $"{mode.DisplayName} 扫码登录（凭据保存在你的外部服务端）", Style.labelSize, Style.ink);
            Box(heading.rectTransform, 24f, 14f, qrPanel.rect.width - 180f, 48f);
            var qrBox = Rect(qrPanel, "QrBox");
            Box(qrBox, 48f, 88f, 260f, 260f);
            RoundedSurface(qrBox, Color.white, 14f, false);
            var qrImg = Rect(qrBox, "QrImage").gameObject.AddComponent<RawImage>();
            Box(qrImg.rectTransform, 10f, 10f, 240f, 240f);
            qrImg.raycastTarget = false;
            var statusTxt = PanelText(qrPanel, "Status", "正在向外部服务请求登录二维码…", Style.labelSize, Style.ink);
            statusTxt.textWrappingMode = TextWrappingModes.Normal;
            Box(statusTxt.rectTransform, 344f, 108f, qrPanel.rect.width - 388f, 180f);
            At(qrPanel, "刷新二维码", () => OpenExternalAuthPopup(mode), 344f, 300f, 160f, 48f);

            StopExternalQrLogin();
            extQrCoroutine = StartCoroutine(ExternalQrLoginRoutine(mode.Id, qrImg, statusTxt));
        }

        IEnumerator ExternalQrLoginRoutine(string modeId, RawImage qrImg, TMP_Text statusTxt)
        {
            ExternalQrStartResult started = null;
            yield return Network.ExternalClient.StartQrLogin(modeId, r => started = r);
            if (!qrImg || !statusTxt) yield break;
            if (started == null || !started.Ok)
            {
                statusTxt.text = $"获取二维码失败：{started?.Error ?? "未知错误"}";
                yield break;
            }
            if (!string.IsNullOrEmpty(started.QrUrl))
            {
                extQrTexture = BilibiliLoginCode.Render(started.QrUrl);
                if (extQrTexture != null)
                {
                    qrImg.texture = extQrTexture;
                    statusTxt.text = string.IsNullOrEmpty(started.Hint) ? "请使用对应客户端扫描左侧二维码确认登录" : started.Hint;
                }
                else
                {
                    statusTxt.text = "二维码内容过长，请在外部服务的网页端完成登录。";
                }
            }
            else if (!string.IsNullOrEmpty(started.UserCode))
            {
                statusTxt.text = $"请在 {started.VerificationUrl} 输入验证码：\n{started.UserCode}";
            }

            float deadline = Time.realtimeSinceStartup + started.ExpiresInSec;
            while (Time.realtimeSinceStartup < deadline && qrImg && statusTxt)
            {
                yield return new WaitForSecondsRealtime(started.PollIntervalSec);
                if (!qrImg || !statusTxt) yield break;
                ExternalQrPollResult polled = null;
                yield return Network.ExternalClient.PollQrLogin(modeId, started.SessionId, r => polled = r);
                if (!qrImg || !statusTxt) yield break;
                if (polled == null || !polled.Ok) continue;
                if (polled.Status == "scanned")
                {
                    statusTxt.text = "已扫码，请在手机端确认…";
                }
                else if (polled.Status == "confirmed")
                {
                    ResetExternalFilters();
                    ClosePopup();
                    Feedback(string.IsNullOrEmpty(polled.Account) ? "登录成功" : $"已登录：{polled.Account}");
                    RefreshExternal(forceMetadata: true);
                    yield break;
                }
                else if (polled.Status == "expired")
                {
                    statusTxt.text = "二维码已过期，请点击「刷新二维码」";
                    yield break;
                }
                else if (polled.Status == "failed")
                {
                    statusTxt.text = string.IsNullOrEmpty(polled.Message) ? "登录失败，请重试" : polled.Message;
                    yield break;
                }
            }
            if (statusTxt) statusTxt.text = "二维码已过期，请点击「刷新二维码」";
        }

        IEnumerator LogoutExternalModeRoutine(string modeId)
        {
            bool ok = false;
            string err = "";
            yield return Network.ExternalClient.LogoutMode(modeId, (s, e) => { ok = s; err = e; });
            if (ok) ResetExternalFilters();
            Feedback(ok ? "已退出外部源账号" : (string.IsNullOrEmpty(err) ? "退出失败" : err));
            RefreshExternal(forceMetadata: true);
        }
    }
}
