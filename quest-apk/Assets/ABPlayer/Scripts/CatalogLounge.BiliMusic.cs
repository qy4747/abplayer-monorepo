using System;
using System.Collections;
using System.Globalization;
using System.Linq;
using TMPro;
using UnityEngine;
using static ABPlayer.CatalogWidgets;
using FavoriteMusic = ABPlayer.BilibiliClient.FavoriteMusic;

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        void InvalidateBiliMusic()
        {
            if (!loungeBiliMode || !states.TryGetValue(LoungeSourceId + "/" + LoungeSourceId, out var state)) return;
            loungeDetailVersion++;
            ClearLoungePlaylistDrill(restoreParent: false);
            loungeItemMap.Clear();
            state.Search = "";
            state.Invalidate();
            if (!InLounge) return;
            if (visible && !IsComicReaderOpen) Show();
            else rebuildOnReturn = true;
        }

        IEnumerator BrowseBiliMusic(CatalogBrowseState state, int version, Action<CatalogPage> done)
        {
            var client = Repository.Bilibili;
            var page = new CatalogPage();
            if (!client.LoggedIn) { done(page); yield break; }
            bool ok = false;
            yield return client.EnsureFavoriteFolders(success => ok = success, refresh: string.IsNullOrEmpty(state.Search));
            if (state.Version != version) yield break;
            if (!ok || client.Mid <= 0)
            {
                page.Message = "读取 B站收藏夹失败，点此重试";
                done(page);
                yield break;
            }
            var source = new FavoriteMusic(client, FavoriteMusic.Selection(client.Mid), () => loungeDetailVersion);
            LoungeListing listing = null;
            yield return source.Browse(new LoungeQuery { Search = state.Search },
                (list, error) => { listing = list; page.Message = error; });
            if (state.Version != version || !source.Current) yield break;
            if (listing != null)
                foreach (var item in listing.Items) page.Items.Add(WrapLoungeItem(loungeItemMap, item));
            done(page);
            if (visible && InLounge && !popover && client.FavoriteFolders.Count > 0 &&
                !PlayerPrefs.HasKey(FavoriteMusic.PrefKey(client.Mid)) && string.IsNullOrEmpty(state.Search))
                OpenBiliMusicFolders();
        }

        void OpenBiliMusicFolders()
        {
            var client = Repository.Bilibili;
            if (client.Mid <= 0 || client.FavoriteFolders.Count == 0)
            {
                Feedback(State.Loading ? "正在读取收藏夹…" : "暂无可用的 B站收藏夹，请刷新重试");
                return;
            }
            loungeDetailVersion++;
            long mid = client.Mid;
            var folders = client.FavoriteFolders.ToArray();
            var selected = FavoriteMusic.Selection(mid);
            selected.IntersectWith(folders.Select(f => f.Id.ToString(CultureInfo.InvariantCulture)));
            bool online = FavoriteMusic.OnlineLyrics(mid);
            const int columns = 3, perPage = 15;
            int page = 0;
            int pages = (folders.Length + perPage - 1) / perPage;
            float h = Style.tabSize.y, pitch = h + 12;
            float bottom = 84 + pitch * Mathf.CeilToInt(Math.Min(perPage, folders.Length) / (float)columns);
            var panel = Popup("管理 B站收藏夹", bottom + pitch * 2 + 24);
            float width = panel.rect.width;
            var title = PanelText(panel, "Title", "选择在漫听中显示的收藏夹", Style.labelSize, Style.ink);
            Box(title.rectTransform, 24, 14, width - 200, 50);
            var grid = Rect(panel, "收藏夹");
            Box(grid, 24, 78, width - 48, bottom - 78);
            float cell = (width - 36) / columns;
            void Draw()
            {
                Clear(grid);
                int start = page * perPage;
                for (int i = 0; i < perPage && i + start < folders.Length; i++)
                {
                    var folder = folders[start + i];
                    string id = folder.Id.ToString(CultureInfo.InvariantCulture);
                    string caption = (selected.Contains(id) ? "已选  " : "") + folder.Title + "  ·  " + folder.MediaCount;
                    var button = At(grid, caption, () =>
                    {
                        if (!selected.Add(id)) selected.Remove(id);
                        Draw();
                    }, i % columns * cell, i / columns * pitch, cell - 12, h, selected.Contains(id));
                    var label = button.GetComponentInChildren<TMP_Text>(true);
                    label.textWrappingMode = TextWrappingModes.NoWrap;
                    label.overflowMode = SafeEllipsis(label.font);
                }
                title.text = $"选择在漫听中显示的收藏夹  ·  已选 {selected.Count} 个" + (pages > 1 ? $"    {page + 1}/{pages}" : "");
            }
            Draw();
            if (pages > 1)
            {
                At(panel, "上一页", () => { if (page > 0) { page--; Draw(); } }, 24, bottom + pitch, 120, h);
                At(panel, "下一页", () => { if (page + 1 < pages) { page++; Draw(); } }, 156, bottom + pitch, 120, h);
            }
            string LyricsCaption() => online ? "联网歌词  开" : "联网歌词  关";
            var toggle = At(panel, LyricsCaption(), null, 24, bottom, 190, h, online);
            toggle.onClick.AddListener(() =>
            {
                online = !online;
                SetPillSelected(toggle, online);
                toggle.GetComponentInChildren<TMP_Text>().text = LyricsCaption();
            });
            var info = PanelText(panel, "LyricsTip", "无人工字幕时，仅向 LRCLIB 发送歌名，按歌手和时长在本机匹配。", Style.smallSize, Style.muted);
            Box(info.rectTransform, 230, bottom, width - 254, h);
            At(panel, "取消", ClosePopup, width - 304, bottom + pitch, 128, h);
            At(panel, "确定", () =>
            {
                if (!client.LoggedIn || mid != client.Mid || !InLounge || !loungeBiliMode) { ClosePopup(); return; }
                PlayerPrefs.SetString(FavoriteMusic.PrefKey(mid), string.Join(",", selected));
                PlayerPrefs.SetInt(FavoriteMusic.LyricsKey(mid), online ? 1 : 0);
                PlayerPrefs.Save();
                State.Search = "";
                Reload();
            }, width - 164, bottom + pitch, 140, h, true);
        }
    }
}
