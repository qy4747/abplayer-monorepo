using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEngine;

namespace ABPlayer
{
    internal sealed class CatalogFavorites
    {
        [Serializable] internal sealed class Bookmark { public CatalogMedia Media; }
        readonly Dictionary<string, Bookmark> entries = new();
        readonly string key;
        readonly bool temporary;
        public IEnumerable<Bookmark> Entries => entries.Values;
        public const string DefaultPrefsKey = "ABPlayer.Catalog.Favorites.v2";

        public CatalogFavorites(bool temporary, string prefsKey = DefaultPrefsKey, string legacyPrefsKey = null)
        {
            this.temporary = temporary;
            key = prefsKey;
            if (temporary) return;
            string raw = PlayerPrefs.HasKey(key) ? PlayerPrefs.GetString(key, "[]")
                : (!string.IsNullOrEmpty(legacyPrefsKey) && PlayerPrefs.HasKey(legacyPrefsKey) ? PlayerPrefs.GetString(legacyPrefsKey, "[]") : "[]");
            bool migrated = !PlayerPrefs.HasKey(key) && !string.IsNullOrEmpty(legacyPrefsKey) && PlayerPrefs.HasKey(legacyPrefsKey);
            bool filteredLegacy = false;
            try
            {
                foreach (var item in JsonConvert.DeserializeObject<List<Bookmark>>(raw) ?? new List<Bookmark>())
                {
                    if (item?.Media == null || string.IsNullOrEmpty(item.Media.Uri)) continue;
                    if (CatalogMedia.IsUnsupportedSource(item.Media.Source, item.Media.Uri))
                    {
                        filteredLegacy = true;
                        continue;
                    }
                    string healedCover = HealProxiedImageUrl(item.Media.Cover);
                    string healedAvatar = HealProxiedImageUrl(item.Media.Avatar);
                    if (!string.Equals(healedCover, item.Media.Cover, StringComparison.Ordinal) ||
                        !string.Equals(healedAvatar, item.Media.Avatar, StringComparison.Ordinal))
                    {
                        item.Media.Cover = healedCover;
                        item.Media.Avatar = healedAvatar;
                        filteredLegacy = true;
                    }
                    entries[item.Media.CanonicalKey] = item;
                }
            }
            catch (JsonException) { Debug.LogWarning("收藏夹记录格式无效"); }
            if ((migrated && entries.Count > 0) || filteredLegacy)
            {
                PlayerPrefs.SetString(key, JsonConvert.SerializeObject(entries.Values));
                PlayerPrefs.Save();
            }
        }

        internal static string HealProxiedImageUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return url;
            string unwrapped = SpatialClient.UnwrapCoverUrl(url);
            if (!string.Equals(unwrapped, url, StringComparison.Ordinal))
                return BilibiliClient.NormalizeImageUrl(unwrapped);
            return url;
        }

        internal static string RewriteServiceUrl(string url, string activeOrigin)
        {
            if (string.IsNullOrEmpty(url)) return url;
            string healed = HealProxiedImageUrl(url);
            if (!string.Equals(healed, url, StringComparison.Ordinal)) return healed;
            if (string.IsNullOrEmpty(activeOrigin)) return url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || !Uri.TryCreate(activeOrigin, UriKind.Absolute, out var origin)) return url;
            string path = target.AbsolutePath;
            if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) return url;
            return origin.GetLeftPart(UriPartial.Authority) + target.PathAndQuery;
        }

        internal static string RewriteExternalUrl(string url, string liveOrigin, string liveMediaOrigin)
        {
            if (string.IsNullOrEmpty(url)) return url;
            string healed = HealProxiedImageUrl(url);
            return ExternalSourceRules.RehydrateBookmarkMediaUrl(healed, liveOrigin, liveMediaOrigin);
        }

        public bool Contains(CatalogMedia media) =>
            media != null && !CatalogMedia.IsUnsupportedSource(media.Source, media.Uri) && entries.ContainsKey(media.CanonicalKey);

        public void Set(CatalogMedia media, bool value)
        {
            if (media == null || CatalogMedia.IsUnsupportedSource(media.Source, media.Uri)) return;
            if (value)
            {
                entries[media.CanonicalKey] = new Bookmark { Media = media };
            }
            else entries.Remove(media.CanonicalKey);
            if (!temporary)
            {
                PlayerPrefs.SetString(key, JsonConvert.SerializeObject(entries.Values));
                PlayerPrefs.Save();
            }
        }
    }

    internal sealed class PcFolderRecentHistory
    {
        [Serializable]
        internal sealed class Entry
        {
            public int FileId;
            public string LibraryId = "";
            public string Title = "";
            public long FileBytes;
            public long PlayedAtUtcMs;
        }

        public const string DefaultPrefsKey = "ABPlayer.PcFolders.Recent.v1";
        const int MaxEntries = 80;
        readonly List<Entry> entries = new();
        readonly string key;
        readonly bool temporary;

        public int Count => entries.Count;

        public PcFolderRecentHistory(bool temporary, string prefsKey = DefaultPrefsKey)
        {
            this.temporary = temporary;
            key = prefsKey;
            if (temporary) return;
            string raw = PlayerPrefs.HasKey(key) ? PlayerPrefs.GetString(key, "[]") : "[]";
            try
            {
                foreach (var item in JsonConvert.DeserializeObject<List<Entry>>(raw) ?? new List<Entry>())
                {
                    if (item == null || item.FileId < AvmFolderBrowser.FirstFileId || string.IsNullOrWhiteSpace(item.Title))
                        continue;
                    if (entries.Exists(e => e.FileId == item.FileId && string.Equals(e.LibraryId ?? "", item.LibraryId ?? "", StringComparison.Ordinal)))
                        continue;
                    entries.Add(item);
                    if (entries.Count >= MaxEntries) break;
                }
            }
            catch (JsonException) { Debug.LogWarning("PC 文件夹最近播放记录格式无效"); }
        }

        public List<CatalogMedia> ToMediaList()
        {
            var list = new List<CatalogMedia>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                list.Add(new CatalogMedia
                {
                    Source = "local",
                    LibraryId = e.LibraryId,
                    MovieId = e.FileId,
                    FileId = e.FileId,
                    Title = e.Title,
                    Uri = CatalogMedia.AvmPartUri(e.FileId, e.FileId),
                    FileBytes = e.FileBytes,
                    RecentPlayedAtUtcMs = e.PlayedAtUtcMs
                });
            }
            return list;
        }

        public bool Record(CatalogMedia media)
        {
            if (media == null || !media.IsPcFile || media.FileId < AvmFolderBrowser.FirstFileId) return false;
            string title = (media.Title ?? "").Trim();
            if (string.IsNullOrEmpty(title)) return false;
            string lib = media.LibraryId ?? "";
            long prevBytes = 0L;
            entries.RemoveAll(e =>
            {
                bool match = e.FileId == media.FileId &&
                    (string.IsNullOrEmpty(e.LibraryId) || string.IsNullOrEmpty(lib) || string.Equals(e.LibraryId, lib, StringComparison.Ordinal));
                if (match && e.FileBytes > prevBytes) prevBytes = e.FileBytes;
                return match;
            });
            entries.Insert(0, new Entry
            {
                FileId = media.FileId,
                LibraryId = lib,
                Title = title,
                FileBytes = media.FileBytes > 0L ? media.FileBytes : prevBytes,
                PlayedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            if (entries.Count > MaxEntries)
                entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
            Save();
            return true;
        }

        public bool Remove(int fileId, string libraryId = null)
        {
            if (fileId < AvmFolderBrowser.FirstFileId) return false;
            int removed = entries.RemoveAll(e => e.FileId == fileId &&
                (string.IsNullOrEmpty(libraryId) || string.IsNullOrEmpty(e.LibraryId) || string.Equals(e.LibraryId, libraryId, StringComparison.Ordinal)));
            if (removed <= 0) return false;
            Save();
            return true;
        }

        public bool Clear()
        {
            if (entries.Count == 0) return false;
            entries.Clear();
            Save();
            return true;
        }

        void Save()
        {
            if (temporary) return;
            PlayerPrefs.SetString(key, JsonConvert.SerializeObject(entries));
            PlayerPrefs.Save();
        }
    }

    internal sealed class DeviceFolderRecentHistory
    {
        public const int MaxEntries = 40;

        sealed class Entry
        {
            public string Uri = "";
            public string FilePath = "";
            public string ContentUri = "";
            public string Title = "";
            public string Folder = "";
            public long FileBytes;
            public float Duration;
            public long PlayedAtUtcMs;
        }

        readonly List<Entry> entries = new();
        readonly string key;
        readonly bool temporary;

        public int Count => entries.Count;

        public DeviceFolderRecentHistory(bool temporary, string prefsKey = DeviceFolderRules.RecentPrefsKey)
        {
            this.temporary = temporary;
            key = prefsKey;
            if (temporary) return;
            string raw = PlayerPrefs.HasKey(key) ? PlayerPrefs.GetString(key, "[]") : "[]";
            try
            {
                foreach (var item in JsonConvert.DeserializeObject<List<Entry>>(raw) ?? new List<Entry>())
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Uri) || string.IsNullOrWhiteSpace(item.Title))
                        continue;
                    if (entries.Exists(e => string.Equals(e.Uri, item.Uri, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    entries.Add(item);
                    if (entries.Count >= MaxEntries) break;
                }
            }
            catch (JsonException) { Debug.LogWarning("头显本地最近播放记录格式无效"); }
        }

        public List<CatalogMedia> ToMediaList()
        {
            var list = new List<CatalogMedia>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                bool vr = RemoteMediaRules.TryDetectVrAndStereoFromFilename(e.Title, out string proj, out string layout);
                list.Add(new CatalogMedia
                {
                    Source = DeviceFolderRules.SourceId,
                    Uri = e.Uri,
                    Value = e.Uri,
                    Title = e.Title,
                    Author = string.IsNullOrEmpty(e.Folder) ? "头显本地" : e.Folder,
                    FileBytes = e.FileBytes,
                    Duration = e.Duration,
                    Projection = vr ? proj : "flat",
                    Layout = vr ? layout : "mono",
                    Native = vr && (layout == "sbs" || layout == "tb"),
                    DeviceKind = DeviceMediaKind.Video,
                    DeviceFilePath = e.FilePath ?? "",
                    DeviceContentUri = e.ContentUri ?? "",
                    RecentPlayedAtUtcMs = e.PlayedAtUtcMs
                });
            }
            return list;
        }

        public bool Record(CatalogMedia media)
        {
            if (media == null || media.Source != DeviceFolderRules.SourceId || string.IsNullOrWhiteSpace(media.Uri))
                return false;
            string title = (media.Title ?? "").Trim();
            if (string.IsNullOrEmpty(title)) return false;
            string uri = media.Uri.Trim();
            long prevBytes = 0L;
            float prevDur = 0f;
            entries.RemoveAll(e =>
            {
                bool match = string.Equals(e.Uri, uri, StringComparison.OrdinalIgnoreCase);
                if (match)
                {
                    if (e.FileBytes > prevBytes) prevBytes = e.FileBytes;
                    if (e.Duration > prevDur) prevDur = e.Duration;
                }
                return match;
            });
            entries.Insert(0, new Entry
            {
                Uri = uri,
                FilePath = media.DeviceFilePath ?? DeviceFolderRules.ExtractLocalFilePath(uri),
                ContentUri = media.DeviceContentUri ?? (DeviceFolderRules.IsContentUri(uri) ? uri : ""),
                Title = title,
                Folder = string.IsNullOrWhiteSpace(media.Author) ? "头显本地" : media.Author.Trim(),
                FileBytes = media.FileBytes > 0L ? media.FileBytes : prevBytes,
                Duration = media.Duration > 0f ? media.Duration : prevDur,
                PlayedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            if (entries.Count > MaxEntries)
                entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
            Save();
            return true;
        }

        public bool Remove(string uri)
        {
            if (string.IsNullOrWhiteSpace(uri)) return false;
            int removed = entries.RemoveAll(e => string.Equals(e.Uri, uri.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed <= 0) return false;
            Save();
            return true;
        }

        public bool Clear()
        {
            if (entries.Count == 0) return false;
            entries.Clear();
            Save();
            return true;
        }

        void Save()
        {
            if (temporary) return;
            PlayerPrefs.SetString(key, JsonConvert.SerializeObject(entries));
            PlayerPrefs.Save();
        }
    }
}
