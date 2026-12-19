using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    public sealed class CatalogBrowseState
    {
        public string Tab = "recommend", Search = "", Sort = "added_desc", Partition = "129", Preset = "dynamic", Collection = "", FavFolderId = "";
        public string LiveSection = "";
        public long UploaderMid;
        public string UploaderName = "", UploaderAvatar = "", UploaderOrder = "pubdate";
        public int UploaderArchiveCount = -1;
        public readonly Dictionary<string, HashSet<string>> Filters = new();
        public readonly List<CatalogMedia> Items = new();
        public string Next = "", Message = "";
        public float Offset;
        public int Version;
        // Version changes on every page request. Generation spans all pages of one listing.
        internal int Generation { get; private set; }
        internal float NextAppendRetryAt;
        public bool Loaded, Loading;
        internal ShortVideoDeck Shorts;
        internal AvmFolderBrowser Folders;
        public void Toggle(string field, string value)
        {
            if (!Filters.TryGetValue(field, out var values)) Filters[field] = values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!values.Add(value)) values.Remove(value);
            if (values.Count == 0) Filters.Remove(field);
        }
        public bool Selected(string field, string value) => Filters.TryGetValue(field, out var values) && values.Contains(value);
        public void Invalidate(bool resetCollection = false, bool resetFavFolder = false)
        {
            Loaded = Loading = false;
            Version++;
            Generation++;
            NextAppendRetryAt = 0f;
            Next = Message = "";
            Offset = 0;
            Shorts = null;
            Items.Clear();
            if (resetCollection) { Collection = ""; Folders = null; }
            if (resetFavFolder) FavFolderId = "";
        }
    }

    public sealed class AvmClient
    {
        readonly NetworkManager network;
        readonly CatalogTransport http;
        internal AvmClient(NetworkManager network, CatalogTransport http) { this.network = network; this.http = http; }
        public IEnumerator Get(string path, Action<JObject, long> done) => http.Request(true, path, (json, code) =>
        {
            network.Catalog.ReportAvmRequestResult(json != null, code);
            done?.Invoke(json, code);
        });
        public IEnumerator ToggleFavorite(int id, Action<JObject, long> done) => http.Request(true, "/api/movies/" + id + "/toggle", (json, code) =>
        {
            network.Catalog.ReportAvmRequestResult(json != null, code);
            done?.Invoke(json, code);
        }, "POST", new JObject { ["field"] = "favorite" });
        public string Asset(string path) => CatalogTransport.Url(network.avmOrigin, path);
        static IEnumerable<JObject> Rows(JObject json) => (json?["items"] as JArray ?? new JArray()).OfType<JObject>();
        public IEnumerator Browse(CatalogBrowseState state, string cursor, Action<CatalogPage> done)
        {
            var page = new CatalogPage();
            if (string.IsNullOrWhiteSpace(network.avmOrigin))
            {
                page.Message = "尚未配置 AVM 片匣，可在设置中填写地址";
                done(page);
                yield break;
            }
            if (state.Tab is AvmFolderBrowser.Tab or AvmFolderBrowser.Photos)
            {
                int version = state.Version;
                var folders = state.Folders ??= new AvmFolderBrowser(state.Tab == AvmFolderBrowser.Photos);
                yield return http.Request(true, folders.RequestPath, (json, code) =>
                {
                    if (version != state.Version) return;
                    // A disconnected media volume does not mean the AVM server is offline.
                    network.Catalog.ReportAvmRequestResult(json != null || code == 503, code);
                    folders.ReadPage(page, json, code);
                });
                done(page);
                yield break;
            }
            int pageNo = int.TryParse(cursor, out var n) ? n : 1;
            string path;
            switch (state.Tab)
            {
                case "actresses": path = "/api/actresses?sort=count&q=" + CatalogTransport.Q(state.Search); break;
                case "collections": path = state.Collection == "" ? "/api/collections" : "/api/collections/" + CatalogTransport.Q(state.Collection) + "?page=" + pageNo; break;
                case "recent": path = "/api/recent-watch?page=" + pageNo; break;
                default:
                    path = "/api/movies?page_size=36&page=" + pageNo + "&sort=" + CatalogTransport.Q(state.Sort) + "&q=" + CatalogTransport.Q(state.Search);
                    foreach (var filter in state.Filters)
                        if (!MultiScalar(filter)) path += "&" + filter.Key + "=" + CatalogTransport.Q(string.Join(",",filter.Value));
                    break;
            }
            if (state.Tab == "recent" && pageNo == 1)
                yield return Get("/api/continue-watching", (json, _) => AddMovies(json));
            yield return Get(path, (json, code) =>
            {
                if (json == null) { page.Message = CatalogTransport.Error(code); return; }
                if (state.Tab == "actresses" || (state.Tab == "collections" && state.Collection == ""))
                {
                    foreach (var row in Rows(json))
                    {
                        string name = (string)row["name"];
                        if (string.IsNullOrEmpty(name) || !Contains(name, state.Search)) continue;
                        bool actress = state.Tab == "actresses";
                        page.Items.Add(new CatalogMedia { Source = "local", Group = state.Tab, Value = actress ? name : (string)row["id"],
                            Uri = state.Tab + ":" + (actress ? name : (string)row["id"]), Title = name, Author = (string)row["description"] ?? (row["count"] == null ? "" : row["count"] + " 部作品"),
                            Cover = actress ? Asset("/api/avatar/" + CatalogTransport.Q(name)) : null });
                    }
                }
                else AddMovies(json);
                if (pageNo < ((int?)json["pages"] ?? 1)) page.Next = (pageNo + 1).ToString();
            });
            done(page);
            void AddMovies(JObject json)
            {
                foreach (var row in Rows(json))
                {
                    if (state.Tab == "movies" && state.Filters.Any(f => MultiScalar(f) && !f.Value.Contains((string)row[f.Key] ?? ""))) continue;
                    var media = CatalogMedia.Local(row, network.avmOrigin);
                    if (media == null || page.Items.Exists(i => i.Key == media.Key)) continue;
                    network.Catalog.SyncLocalFavorite(media, media.LibraryFavorite);
                    if (state.Tab != "movies" && !Contains(media.Title + " " + media.Author, state.Search)) continue;
                    page.Items.Add(media);
                }
            }
        }
        static bool MultiScalar(KeyValuePair<string, HashSet<string>> filter) => (filter.Key == "studio" || filter.Key == "series") && filter.Value.Count > 1;
        internal static bool Contains(string value, string search) => string.IsNullOrEmpty(search) || (value ?? "").IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
