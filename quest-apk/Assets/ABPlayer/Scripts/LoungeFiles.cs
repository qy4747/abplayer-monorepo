using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    // A directory is a work. Siblings become chapters without stat'ing or extracting their contents.
    internal sealed class LoungeFiles : ILoungeComicSource, ILoungeMusicSource
    {
        readonly NetworkManager network;
        readonly CloudDriveEntry drive;
        readonly CloudDriveClient cloud;
        readonly string root;
        readonly string legacyRoot;
        readonly bool pc;
        readonly string customTitle;
        readonly string customSubtitle;
        internal bool PicturesOnly => pc;
        internal bool IsLocalDevice => drive == null && !pc;
        internal const string PublicRelativePath = "Download/ABPlayer/Lounge";
        internal static string LocalGuideText =>
            "把漫画或音乐放入 Quest/" + PublicRelativePath + "（支持文件夹 / ZIP / CBZ，MP3 / FLAC / M4A / OGG / WAV + 同名 .lrc），再点刷新";
        string library;
        public string Key => drive != null ? "cloud/" + drive.Id : pc ? "photos/" + library : "device";
        public string Title => !string.IsNullOrEmpty(customTitle) ? customTitle
            : drive != null ? drive.Name : pc ? "电脑图片" : "本机目录";
        internal string Subtitle => !string.IsNullOrEmpty(customSubtitle) ? customSubtitle
            : drive != null ? FormatCloudSubtitle(drive) : pc ? "电脑片库" : PublicRelativePath;

        internal static string ResolvePublicLocalRoot()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var env = new AndroidJavaClass("android.os.Environment");
                using var dl = env.CallStatic<AndroidJavaObject>("getExternalStoragePublicDirectory",
                    env.GetStatic<string>("DIRECTORY_DOWNLOADS"));
                string dlPath = dl?.Call<string>("getAbsolutePath");
                if (!string.IsNullOrWhiteSpace(dlPath))
                {
                    string pub = Path.Combine(dlPath, "ABPlayer", "Lounge");
                    Directory.CreateDirectory(pub);
                    return pub;
                }
            }
            catch (Exception ex) { Debug.LogWarning("[LoungeFiles] Public Download dir unavailable: " + ex.Message); }
#endif
            return Path.Combine(Application.persistentDataPath, "Lounge");
        }

        internal static string FormatCloudSubtitle(CloudDriveEntry d)
        {
            if (d == null) return "共享网盘";
            string kindLabel = d.Kind switch
            {
                RemoteMediaRules.Kind115Open => "115网盘",
                RemoteMediaRules.KindOpenList => "OpenList",
                _ => "WebDAV"
            };
            string detail = "";
            if (!string.IsNullOrWhiteSpace(d.BaseUrl) && Uri.TryCreate(d.BaseUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                detail = uri.Host;
            else if (!string.IsNullOrWhiteSpace(d.Username))
                detail = d.Username;
            else if (!string.IsNullOrWhiteSpace(d.RootPath) && d.RootPath != "/")
                detail = d.RootPath.Trim('/');
            return string.IsNullOrEmpty(detail) ? kindLabel : kindLabel + " · " + detail;
        }

        internal static string FormatCloudTitle(CloudDriveEntry d, IReadOnlyList<CloudDriveEntry> all)
        {
            if (d == null) return "网盘";
            string name = string.IsNullOrWhiteSpace(d.Name) ? "未命名网盘" : d.Name.Trim();
            if (all == null) return name;
            int duplicates = 0;
            for (int i = 0; i < all.Count; i++)
                if (all[i] != null && string.Equals(all[i].Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))
                    duplicates++;
            if (duplicates <= 1) return name;
            string suffix = "";
            if (!string.IsNullOrWhiteSpace(d.RootPath) && d.RootPath != "/")
                suffix = d.RootPath.Trim('/');
            else if (!string.IsNullOrWhiteSpace(d.BaseUrl) && Uri.TryCreate(d.BaseUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                suffix = uri.Host;
            else if (!string.IsNullOrWhiteSpace(d.Username))
                suffix = d.Username;
            else if (!string.IsNullOrWhiteSpace(d.Id))
                suffix = d.Id.Length > 6 ? d.Id.Substring(0, 6) : d.Id;
            return string.IsNullOrEmpty(suffix) ? name : $"{name} ({suffix})";
        }

        internal LoungeFiles(NetworkManager network, CloudDriveEntry drive = null, bool pc = false,
            string directory = null, IReadOnlyList<CloudDriveEntry> allDrives = null)
        {
            this.network = network;
            this.drive = drive;
            this.pc = pc;
            if (drive != null)
            {
                cloud = new CloudDriveClient(network.CloudDrives, lounge: true);
                root = drive.Kind == RemoteMediaRules.Kind115Open ? "0" : drive.RootPath;
                customTitle = FormatCloudTitle(drive, allDrives);
                customSubtitle = FormatCloudSubtitle(drive);
            }
            else if (pc)
            {
                root = "";
            }
            else if (!string.IsNullOrEmpty(directory))
            {
                root = directory;
            }
            else
            {
                root = ResolvePublicLocalRoot();
                string appDir = Path.Combine(Application.persistentDataPath, "Lounge");
                if (!string.Equals(root, appDir, StringComparison.OrdinalIgnoreCase))
                    legacyRoot = appDir;
            }
        }

        internal static List<LoungeFile> Local(string directory)
        {
            var items = new List<LoungeFile>();
            foreach (var path in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if ((path.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint | FileAttributes.System)) != 0 ||
                    path.Name.StartsWith(".")) continue;
                bool folder = (path.Attributes & FileAttributes.Directory) != 0;
                if (!folder && !LoungeRules.IsFile(path.Name)) continue;
                items.Add(new LoungeFile { Name = path.Name, Id = path.FullName, Url = path.FullName, Folder = folder });
            }
            return items;
        }

        IEnumerator List(string folder, Action<List<LoungeFile>, string> done)
        {
            if (drive == null && !pc)
            {
                yield return LoungeIO.Run(() =>
                {
                    if (folder == root) Directory.CreateDirectory(root);
                    var items = Directory.Exists(folder) ? Local(folder) : new List<LoungeFile>();
                    // Also merge any files left in the legacy app-private Lounge directory when viewing root.
                    if (folder == root && !string.IsNullOrEmpty(legacyRoot) && Directory.Exists(legacyRoot))
                    {
                        var seen = new HashSet<string>(items.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
                        foreach (var old in Local(legacyRoot))
                            if (seen.Add(old.Name)) items.Add(old);
                    }
                    return items;
                }, done);
                yield break;
            }
            var files = new List<LoungeFile>();
            if (pc)
            {
                var transport = new CatalogTransport(network);
                while (true)
                {
                    JObject data = null;
                    long code = 0;
                    string path = "/api/quest/photo-folders?limit=200&offset=" + files.Count + "&folder_id=" + CatalogTransport.Q(folder);
                    yield return transport.Request(true, path, (d, c) => { data = d; code = c; });
                    if (data?["entries"] is not JArray entries) { done(null, CatalogTransport.Error(code)); yield break; }
                    string id = (string)data["library_id"];
                    if (string.IsNullOrEmpty(id) || (library != null && library != id))
                    { done(null, "电脑片库已变更，请重新进入"); yield break; }
                    library = id;
                    foreach (var row in entries.OfType<JObject>())
                    {
                        bool dir = (string)row["kind"] == "folder";
                        var file = new LoungeFile
                        {
                            Id = (string)row[dir ? "folder_id" : "photo_id"], Folder = dir, Name = (string)row["name"]
                        };
                        if (!dir)
                        {
                            file.Url = CatalogTransport.Url(network.avmOrigin, "/api/quest/photos/" + file.Id + "?library=" + CatalogTransport.Q(library));
                            string token = network.Connections.TokenForRequest(network.avmOrigin, file.Url);
                            if (!string.IsNullOrEmpty(token)) file.Headers["X-Access-Token"] = token;
                        }
                        files.Add(file);
                    }
                    if (entries.Count == 0 || files.Count >= ((int?)data["total"] ?? 0)) break;
                }
            }
            else
            {
                for (int page = 1; ; page++)
                {
                    if (network.CloudDrives.FindById(drive.Id) != drive) { done(null, "网盘连接已变更"); yield break; }
                    CloudBrowseResult result = null;
                    yield return cloud.Browse(drive, folder, page, false, r => result = r);
                    if (!string.IsNullOrEmpty(result.Error)) { done(null, result.Error); yield break; }
                    foreach (var entry in result.Items)
                        files.Add(new LoungeFile
                        {
                            Name = entry.Title, Id = entry.Value, Folder = entry.Group == RemoteMediaRules.CloudDriveFolderGroup,
                            Cloud = entry, Client = cloud, Size = entry.FileBytes
                        });
                    if (!result.HasNext) break;
                    if (page >= 200) { done(null, "目录过大，请按作品分文件夹"); yield break; }
                }
            }
            done(files, "");
        }

        public IEnumerator Browse(LoungeQuery query, Action<LoungeListing, string> done)
        {
            string folder = string.IsNullOrEmpty(query.Folder) ? root : query.Folder;
            List<LoungeFile> files = null;
            string error = "";
            yield return List(folder, (list, e) => { files = list; error = e; });
            if (files == null) { done(null, error); yield break; }
            files.Sort((a,b) => LoungeRules.Natural(a.Name, b.Name));
            var result = new LoungeListing();
            bool Matches(string value) => string.IsNullOrWhiteSpace(query.Search) ||
                value.IndexOf(query.Search, StringComparison.OrdinalIgnoreCase) >= 0;
            LoungeFile Sidecar(string name) => files.Find(f => !f.Folder && name.Equals(f.Name, StringComparison.OrdinalIgnoreCase));
            if (query.Music)
            {
                var cover = Sidecar("cover.jpg") ?? Sidecar("folder.jpg");
                foreach (var file in files)
                    if (!file.Folder && LoungeRules.IsMusic(file.Name) && Matches(file.Name))
                        result.Items.Add(new LoungeItem
                        {
                            Kind = LoungeKind.Track, Id = file.Id, Title = Path.GetFileNameWithoutExtension(file.Name),
                            Album = query.Name, Source = this, File = file, Cover = cover,
                            Lrc = Sidecar(Path.ChangeExtension(file.Name, ".lrc"))
                        });
            }
            else
            {
                var pictures = files.Where(f => !f.Folder && LoungeRules.IsPicture(f.Name)).ToList();
                var chapters = files.Where(f => f.Folder || LoungeRules.IsArchive(f.Name)).ToList();
                if (pictures.Count > 0) chapters.Insert(0, new LoungeFile { Folder = true, Id = folder, Name = "本目录图片" });
                if (chapters.Count > 0 && !(pc && folder == root))
                {
                    string title = string.IsNullOrEmpty(query.Name) ? Title : query.Name;
                    if (Matches(title) || chapters.Exists(c => Matches(c.Name)))
                        result.Items.Add(new LoungeItem
                        {
                            Source = this, Kind = LoungeKind.Comic, Title = title, Id = folder,
                            Children = chapters, Cover = pictures.FirstOrDefault(), Seconds = 0
                        });
                }
            }
            foreach (var dir in files)
                if (dir.Folder && Matches(dir.Name))
                    result.Items.Add(new LoungeItem { Title = dir.Name, Id = dir.Id, Kind = LoungeKind.Folder, Source = this });
            done(result, "");
        }

        public IEnumerator Detail(LoungeItem item, Action<LoungeDetail, string> done)
        {
            var result = new LoungeDetail { Title = item.Title, ItemId = item.Id, CoverUrl = item.Cover?.Url ?? "" };
            ComicFavoriteEntry workFavorite = IsLocalDevice && !string.IsNullOrWhiteSpace(item.Id)
                ? ComicFavoriteRules.CreateLoungeLocalEntry(item.Id, item.Label, item.Cover?.Url ?? "")
                : null;
            var chapters = new List<LoungeItem>();
            foreach (var file in item.Children)
                chapters.Add(new LoungeItem
                {
                    Kind = LoungeKind.Chapter, Source = this, Id = item.Id, Episode = file.Id,
                    Title = file.Name, File = file, Index = chapters.Count, Route = "files",
                    FavoriteTemplate = workFavorite
                });
            result.Routes.Add(("files", item.Title, chapters));
            done(result, "");
            yield break;
        }

        public IEnumerator Open(LoungeItem chapter, Action<LoungeChapter, string> done)
        {
            var result = new LoungeChapter { Mode = "auto" };
            string error = "";
            if (chapter.File.Folder)
            {
                List<LoungeFile> files = null;
                yield return List(chapter.File.Id, (list, e) => { files = list; error = e; });
                if (files != null)
                {
                    result.Pages.AddRange(files.Where(f => !f.Folder && LoungeRules.IsPicture(f.Name)));
                    result.Pages.Sort((a,b) => LoungeRules.Natural(a.Name, b.Name));
                }
            }
            else
            {
                LoungeFile archive = null;
                yield return chapter.File.Resolve((f, e) => { archive = f; error = e; });
                if (archive != null)
                    yield return LoungeIO.Run(() => LoungeRules.ListPages(LoungeIO.OpenArchive(archive)),
                        (names, e) =>
                        {
                            error = e;
                            if (names != null)
                                foreach (string name in names) result.Pages.Add(archive.WithEntry(name));
                        });
            }
            if (result.Pages.Count == 0) done(null, string.IsNullOrEmpty(error) ? "本章没有图片，请进入文件夹选择作品" : error);
            else done(result, "");
        }

        public IEnumerator Save(LoungeItem chapter, int page, float ratio, bool finished) { yield break; }

        public IEnumerator Play(LoungeItem track, string quality, Action<LoungeSong, string> done)
        {
            yield return track.File.Resolve((audio, error) =>
            {
                if (audio == null) { done(null, error); return; }
                done(new LoungeSong { Audio = audio, Title = track.Title, Album = track.Album, Cover = track.Cover }, "");
            });
        }

        public IEnumerator Lyrics(LoungeItem track, LoungeSong song, Action<LoungeLyrics> done)
        {
            if (track.Lrc == null) { done(null); yield break; }
            LoungeFile file = null;
            yield return track.Lrc.Resolve((f, _) => file = f);
            if (file == null) { done(null); yield break; }
            yield return LoungeIO.Run(() =>
            {
                using var text = new StreamReader(new MemoryStream(LoungeIO.Bytes(file, false)), true);
                return LoungeLyrics.Parse(text.ReadToEnd());
            }, (lyrics, _) => done(lyrics));
        }
    }
}
