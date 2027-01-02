#if ABPLAYER_PICO
using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        RectTransform douyinNav;
        bool classicDouyin;
        bool CanShowDouyin => InExternalSource && !extFavMode && extAuthorChannel.Length == 0 &&
            DouyinSession.Supports(Network.ExternalSources.ActiveEndpoint, extModeId) &&
            (extChannelId is "recommend" or "app" or "picks" or "follow" or "mine" or "history");

#if UNITY_EDITOR
        void CheckDouyin()
        {
            DouyinLayout = true;
            var grid = Rect(transform, "Douyin layout check").gameObject.AddComponent<CatalogGridLayout>();
            grid.constraintCount = ActiveColumns;
            grid.cellSize = new Vector2(ActiveCellWidth, ActiveCellHeight);
            grid.spacing = new Vector2(ActiveGutter, ActiveRowGap);
            var items = new System.Collections.Generic.List<CatalogMedia> {
                new() { ExternalCoverAspect = 9f / 16 }, new() { ExternalCoverAspect = 16f / 9 }
            };
            grid.Arrange(true, items, ActiveCaptionHeight, true);
            items.Add(new CatalogMedia { ExternalCoverAspect = 1 });
            grid.Arrange(true, items, ActiveCaptionHeight, false);
            if (ActiveColumns != 2 || GridWidth >= GridHeight || grid.Top(1) != 0 ||
                grid.Top(2) != grid.CellHeight(1) + ActiveRowGap || grid.Top(2) >= grid.CellHeight(0) ||
                grid.FirstVisible(0, items.Count) != 0 || grid.FirstVisible(grid.CellHeight(0), items.Count) != 2)
                throw new InvalidOperationException("Douyin waterfall or append mismatch");
            var json = Newtonsoft.Json.Linq.JObject.Parse(@"{'id':'17','actions':{'canLike':true,'likeCount':12,'canCollect':true,'canFollow':true}}");
            var video = DouyinSession.Read(json, "17", "author", 1);
            var response = Newtonsoft.Json.Linq.JObject.Parse(@"{'liked':true,'collected':true,'followed':true}");
            if (DouyinSession.Read(json, "18", "", 1) != null || video == null || !video.CanLike || video.Liked ||
                video.Apply("like", false, response) || !video.Apply("like", true, response) ||
                !video.Apply("like", true, response) || video.Likes != 13 ||
                !video.Apply("collect", true, response) || !video.Collected || video.Favorites != 1 ||
                !video.Apply("follow", true, response) || !video.Followed)
                throw new InvalidOperationException("Douyin account response mismatch");
            DouyinPlayback.CheckControls(this, video);
            CheckCommentReuse();
            DouyinLayout = false;
            Debug.Log("[ABPlayerPICO] Douyin append, actions, portrait/landscape ray clearance and persistent comments verified");
        }

        void CheckCommentReuse()
        {
            main = Rect(transform, "Test catalog");
            var glass = Rect(transform, "SharedBackgroundPanel");
            Surface(glass, Color.white);
            glass.gameObject.AddComponent<PassthroughFrostedPanel>();
            var canvas = Rect(Rect(transform, "SearchPanel"), "Canvas").gameObject.AddComponent<Canvas>();
            var drawer = gameObject.AddComponent<CatalogDetailDrawer>();
            drawer.Initialize(this, canvas);
            Action<BilibiliClient.CommentPage> late = null;
            drawer.OpenComments(new CatalogMedia(), 0, (_, done) => { late = done; return null; });
            var panel = drawer.Front.Find("Comments body");
            var root = drawer.Front.parent;
            var scale = root.localScale;
            var pos = root.localPosition = Vector3.right;
            drawer.OpenComments(new CatalogMedia(), 0, (_, done) =>
            {
                done(new BilibiliClient.CommentPage { Error = "second" });
                return null;
            });
            late(new BilibiliClient.CommentPage { Error = "first" });
            if (!drawer.ExternalCommentsOpen || !panel.gameObject.activeInHierarchy ||
                root.localPosition != pos || root.localScale != scale ||
                panel.Find("Discussion/Comments status").GetComponent<TMP_Text>().text != "second" ||
                drawer.Front.GetComponent<PlayerOverlayCanvas>().releaseOnDisable)
                throw new InvalidOperationException("Comment pose, surface or response identity lost on swipe");
            panel.Find("简介").GetComponent<Button>().onClick.Invoke();
            // The editor fixture has no end-of-frame Destroy pass.
            DestroyImmediate(panel.Find("Introduction viewport/Introduction/Intro title").gameObject);
            drawer.Close();
            if (drawer.CommentsOpen || root.gameObject.activeSelf || !drawer.WantsComments(true) || drawer.WantsComments(false))
                throw new InvalidOperationException("Temporary comment close lost source preference");
            drawer.OpenComments(new CatalogMedia { Title = "新片" }, 0, (_, _) => throw new InvalidOperationException("Wrong tab"));
            if (drawer.Front.Find("Comments body") != panel || !panel.gameObject.activeInHierarchy ||
                panel.Find("Introduction viewport/Introduction/Intro title").GetComponent<TMP_Text>().text != "新片")
                throw new InvalidOperationException("Comment body or selected tab lost");
            drawer.CloseByUser();
            if (drawer.WantsComments(true)) throw new InvalidOperationException("Closed comments will reopen");
        }
#endif

        bool ConfigureDouyinLayout()
        {
            bool mobile = !classicDouyin && CanShowDouyin;
            if (DouyinLayout == mobile) return false;
            DouyinLayout = mobile;
            SizeCatalogHitArea(PanelWidth);
            if (mobile && !douyinNav)
            {
                douyinNav = Rect(body, "Douyin navigation");
                Box(douyinNav, (Style.panel.x - DouyinWidth) * .5f, Style.panel.y - DouyinFooter, DouyinWidth, DouyinFooter);
            }
            douyinNav.gameObject.SetActive(mobile);
            Box((RectTransform)Grid.transform, (Style.panel.x - GridWidth) * .5f, 12, GridWidth, GridHeight);
            return true;
        }

        void ToggleDouyinLayout()
        {
            int anchor = FirstVisibleShort();
            classicDouyin = DouyinLayout;
            HoverHalo?.Clear();
            ConfigureDouyinLayout();
            ConfigureBrowserCells();
            Clear(header);
            BuildToolbar();
            DrawGrid(true, State.Items.Count == 0 ? -1 : anchor);
        }

        void DouyinChannel(string id, string tab = "")
        {
            if (!extChannels.Exists(c => c.Id == id)) { Feedback("当前插件未启用这个频道"); return; }
            if (string.IsNullOrEmpty(State.Search) && id != "mine") { SelectExternalChannel(id); return; }
            State.Search = "";
            ResetExternalFilters();
            extChannelId = id;
            if (tab.Length > 0) extSelections["tab"] = tab;
            Reload();
        }

        void BuildDouyinToolbar()
        {
            Presentation.SetHeaderHeight(96, DouyinWidth);
            Clear(douyinNav);
            var mode = CurrentExternalMode();
            bool searching = !string.IsNullOrEmpty(State.Search);
            bool mine = !searching && extChannelId == "mine";
            string tab = extSelections.TryGetValue("tab", out string selected) ? selected : "";
            var rule = Rect(douyinNav, "Separator");
            Box(rule, 18, 0, DouyinWidth - 36, 1);
            RoundedSurface(rule, new Color(1, 1, 1, .14f), .5f, false);

            void Tab(RectTransform parent, string name, float x, float width, Action click, bool active = false)
            {
                var button = PillButton(parent, name, click, Style, active, true, 23);
                Box((RectTransform)button.transform, x, parent == header ? 18 : 10, width, 60);
                if (active) button.GetComponentInChildren<TMP_Text>().fontStyle = FontStyles.Bold;
            }

            Tab(header, "经典", 10, 94, ToggleDouyinLayout);
            if (searching)
                Tab(header, "清除搜索", 126, 250, () => { State.Search = ""; Reload(); });
            else if (mine)
            {
                var group = extFilters.Find(g => g.Key == "tab" && g.Options.Count > 0);
                var option = group?.Options.Find(o => o.id == tab).label ?? "我的";
                Tab(header, option + "  ▾", 112, 174, () =>
                {
                    if (group != null) Choose("我的抖音", group.Options.ToArray(), tab, id => SelectExternalFilter("tab", id));
                    else DouyinChannel("mine");
                }, true);
                Tab(header, "账号", 292, 96, () => OpenExternalAuthPopup(mode));
            }
            else
            {
                Tab(header, "推荐", 106, 94, () => DouyinChannel("recommend"), extChannelId == "recommend");
                Tab(header, "精选", 202, 94, () => DouyinChannel("picks"), extChannelId == "picks");
                Tab(header, "历史", 298, 94, () => DouyinChannel("history"), extChannelId == "history");
            }
            search = Input(header, State.Search, "搜索抖音", Style, OnSearchSubmitted);
            Box((RectTransform)search.transform, 402, 16, 320, 64);

            Tab(douyinNav, "首页", 14, 132, () => DouyinChannel("recommend"),
                !searching && extChannelId is "recommend" or "picks" or "app" or "history");
            Tab(douyinNav, "关注", 150, 126, () => DouyinChannel("follow"), !searching && extChannelId == "follow");
            var play = PillButton(douyinNav, "刷视频", PlayVisibleShort, Style, false, false, 23);
            Box((RectTransform)play.transform, 295, 10, 154, 60);
            play.GetComponentInChildren<TMP_Text>().fontStyle = FontStyles.Bold;
            Tab(douyinNav, "收藏", 466, 126, () => DouyinChannel("mine", "collect"), mine && tab == "collect");
            Tab(douyinNav, mode?.SignedIn == true ? "我的" : "登录", 600, 130, () =>
            {
                if (mode?.SignedIn == true) DouyinChannel("mine", "likes");
                else OpenExternalAuthPopup(mode);
            }, mine && tab != "collect");
        }
    }
}
#endif
