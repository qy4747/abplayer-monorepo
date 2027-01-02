using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    // A separate navigation source. The server owns all paths, including the
    // root selection. We only retain opaque folder IDs and the visible page.
    internal sealed class AvmFolderBrowser
    {
        internal const string Tab = "folders";
        internal const string Photos = "photos";
        internal const string Recent = "pc_recent";
        public bool IsPhotos { get; }
        public AvmFolderBrowser(bool photos = false) => IsPhotos = photos;
        internal const int FirstFileId = 1 << 30;
        const int PageSize = 60;
        sealed class Location
        {
            public string Id = "", Name = "";
            public int Start;
            public float Scroll;
        }

        readonly Stack<Location> parents = new();
        Location here = new();
        string libraryId;
        internal string LibraryId => libraryId;
        public int Total { get; private set; }
        public bool Scanning { get; private set; }
        public bool IsRoot => parents.Count == 0;
        public bool HasPrevious => here.Start > 0;
        public bool HasNext => Total - here.Start > PageSize;
        public int PageNumber => here.Start / PageSize + 1;
        public int PageCount => 1 + Math.Max(0, Total - 1) / PageSize;
        string RootCaption => IsPhotos ? "图片查看" : "视频查看";
        public string Caption => IsRoot ? RootCaption : parents.Count == 1 ? RootCaption + "  /  " + here.Name
            : parents.Peek().Name + "  /  " + here.Name;
        public string EmptyMessage => Scanning ? "电脑正在扫描文件，稍后请刷新" :
            HasPrevious ? "这一页已没有文件，请返回上一页" :
            IsRoot ? (IsPhotos
                ? "尚未添加图片目录，请在电脑端 ABPlayer 中添加图片文件夹后刷新"
                : "尚未添加视频目录，请在电脑端 ABPlayer 中添加视频文件夹后刷新") :
            IsPhotos ? "这个文件夹中没有支持的图片" : "这个文件夹中没有可播放的视频";
        public string RequestPath => (IsPhotos ? "/api/quest/photo-folders" : "/api/quest/folders") +
            "?limit=" + PageSize + "&offset=" + here.Start +
            (IsRoot ? "" : "&folder_id=" + CatalogTransport.Q(here.Id));

        public static string PhotoPath(CatalogMedia item, bool stereo, bool thumbnail = false)
        {
            string path = (stereo ? "/api/spatial/photos/" : "/api/quest/photos/") + item.PhotoId +
                "?library=" + CatalogTransport.Q(item.LibraryId);
            if (thumbnail) return path + "&thumb=true";
#if ABPLAYER_PICO
            int limit = System.Math.Min(UnityEngine.SystemInfo.maxTextureSize, 8192);
            if (limit > 0) path += "&max_edge=" + (stereo ? limit / 2 : limit);
#endif
            return path;
        }

        public static string VideoThumbPath(CatalogMedia item) =>
            "/api/quest/folder-thumb/" + item.FileId + "?library=" + CatalogTransport.Q(item.LibraryId);

        // Browse an adjacent page without changing the visible page on failure or cancellation.
        public AvmFolderBrowser Adjacent(int direction)
        {
            var next = (AvmFolderBrowser)MemberwiseClone();
            next.here = new Location { Id = here.Id, Name = here.Name, Start = here.Start };
            return next.ChangePage(direction) ? next : null;
        }

        public bool Enter(CatalogMedia item, float scroll)
        {
            if (item.Group != Tab || item.LibraryId != libraryId || !ValidId(item.Value)) return false;
            here.Scroll = scroll;
            parents.Push(here);
            here = new Location { Id = item.Value, Name = item.Title };
            Total = 0;
            return true;
        }

        public float Up()
        {
            here = parents.Pop();
            Total = 0;
            return here.Scroll;
        }

        public bool ChangePage(int direction)
        {
            if (direction < 0 && HasPrevious) here.Start -= PageSize;
            else if (direction > 0 && HasNext) here.Start += PageSize;
            else return false;
            return true;
        }

        static bool ValidId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 128) return false;
            foreach (char c in id) if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        public void ReadPage(CatalogPage page, JObject json, long code)
        {
            if (json == null)
            {
                page.Message = code switch
                {
                    404 when !IsRoot => "文件夹已移除，请返回上一级",
                    404 or 405 => $"请更新电脑端以使用{RootCaption}",
                    503 => "文件夹所在的磁盘离线，请在电脑上检查连接",
                    401 or 403 => "请重新配对电脑后再访问文件夹",
                    0 => "电脑已离线，请检查网络后重试",
                    _ => CatalogTransport.Error(code)
                };
                return;
            }
            try
            {
                var library = (string)json["library_id"];
                if (string.IsNullOrEmpty(library) || (string)json["folder_id"] != here.Id ||
                    (int?)json["offset"] != here.Start || json["entries"] is not JArray rows ||
                    rows.Count > PageSize || ((int?)json["total"] ?? -1) < 0)
                    throw new FormatException();
                if (libraryId != null && libraryId != library && (!IsRoot || HasPrevious))
                {
                    page.Message = "电脑已切换，请返回根目录刷新";
                    return;
                }
                foreach (var token in rows)
                {
                    if (token is not JObject row) throw new FormatException();
                    string name = (string)row["name"];
                    if (string.IsNullOrWhiteSpace(name)) throw new FormatException();
                    if ((string)row["kind"] == "folder")
                    {
                        string id = (string)row["folder_id"];
                        if (!ValidId(id)) throw new FormatException();
                        page.Items.Add(new CatalogMedia { Source = Tab, Group = Tab, LibraryId = library, Value = id,
                            Title = name, Uri = "folder:" + id, FolderOffline = CatalogMedia.Flag(row["offline"]) });
                    }
                    else if (IsPhotos)
                    {
                        int id = (int?)row["photo_id"] ?? 0;
                        if ((string)row["kind"] != "photo" || id <= 0 || IsRoot) throw new FormatException();
                        page.Items.Add(new CatalogMedia { Source = Photos, LibraryId = library, PhotoId = id,
                            Title = name, Uri = "photo:" + id, FileBytes = (long?)row["size"] ?? 0 });
                    }
                    else
                    {
                        int id = (int?)row["file_id"] ?? 0;
                        if ((string)row["kind"] != "file" || id < FirstFileId || (int?)row["movie_id"] != id || IsRoot)
                            throw new FormatException();
                        page.Items.Add(new CatalogMedia { Source = "local", LibraryId = library, MovieId = id, FileId = id,
                            Value = here.Id, Title = name, Uri = CatalogMedia.AvmPartUri(id, id), FileBytes = (long?)row["size"] ?? 0 });
                    }
                }
                Total = (int)json["total"];
                Scanning = CatalogMedia.Flag(json["scanning"]);
                libraryId = library;
            }
            catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException or ArgumentException)
            {
                page.Items.Clear();
                page.Message = "无法读取文件列表，请更新电脑端后重试";
            }
        }
    }
}
