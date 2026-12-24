using System;
using System.Collections.Generic;
using System.IO;

namespace ABPlayer
{
    public enum DeviceMediaKind
    {
        Other = 0,
        Folder = 1,
        Video = 2,
        Photo = 3,
        Music = 4,
        Archive = 5
    }

    public sealed class DeviceMediaRecord
    {
        public string Id = "";
        public string Name = "";
        public string RelativeFolder = "";
        public string ContentUri = "";
        public string FilePath = "";
        public DeviceMediaKind Kind = DeviceMediaKind.Other;
        public long SizeBytes;
        public long DurationMs;
        public long ModifiedEpochSec;
        public string SidecarLrcUri = "";
        public string SidecarLrcPath = "";

        public string PlayUri => !string.IsNullOrEmpty(FilePath)
            ? DeviceFolderRules.BuildFileUri(FilePath)
            : (ContentUri ?? "");

        public string StableKey => !string.IsNullOrEmpty(FilePath)
            ? "path:" + FilePath.ToLowerInvariant()
            : !string.IsNullOrEmpty(ContentUri)
                ? "uri:" + ContentUri
                : "id:" + RelativeFolder + "/" + Name;
    }

    public sealed class DeviceFolderNode
    {
        public string RelativePath = "";
        public string Name = "";
        public readonly List<DeviceFolderNode> Subfolders = new();
        public readonly List<DeviceMediaRecord> Files = new();
        public int VideoCount;
        public int PhotoCount;
        public int MusicCount;
        public int ArchiveCount;
        public int TotalMediaCount => VideoCount + PhotoCount + MusicCount + ArchiveCount;
    }

    public static class DeviceFolderRules
    {
        public const string SourceId = "device_local";
        public const string Tab = "device_local";
        public const string FolderGroup = "device_folder";
        public const string RecentPrefsKey = "ABPlayer.DeviceFolders.Recent";
        public const string AppMediaSubfolder = "Media";
        public const int MaxScanDepth = 6;
        public const int MaxScanEntries = 15000;

        static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".srt", ".ass", ".ssa", ".vtt"
        };

        /// <summary>
        /// Unified playback end-mode eligibility (单条循环 / 自动连播 / 播完返回) shared across all video sources.
        /// Live streams and non-seekable streams stay excluded; every seekable VOD source lets the user choose.
        /// </summary>
        public static bool SupportsPlaybackEndMode(bool isExternalLaunch, string source, bool isBilibiliLive, bool seekable)
        {
            if (isBilibiliLive || !seekable) return false;
            if (isExternalLaunch) return true;
            if (string.IsNullOrEmpty(source)) return false;
            return source switch
            {
                "bilibili" => true,
                "local" => true,
                ExternalSourceRules.SourceId => true,
                RemoteMediaRules.CloudDriveSourceId => true,
                RemoteMediaRules.EmbySourceId => true,
                SourceId => true,
                _ => false
            };
        }

        public static bool IsLocalDeviceUri(string rawUri)
        {
            if (string.IsNullOrWhiteSpace(rawUri)) return false;
            string s = rawUri.Trim();
            return s.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                   s.StartsWith("content://", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsContentUri(string rawUri) =>
            !string.IsNullOrWhiteSpace(rawUri) &&
            rawUri.Trim().StartsWith("content://", StringComparison.OrdinalIgnoreCase);

        public static string BuildFileUri(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return "";
            string trimmed = rawPath.Trim();
            if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            try
            {
                return new Uri(trimmed).AbsoluteUri;
            }
            catch (UriFormatException)
            {
                string normalized = trimmed.Replace('\\', '/');
                if (!normalized.StartsWith("/", StringComparison.Ordinal)) normalized = "/" + normalized;
                var segs = normalized.Split('/');
                for (int i = 0; i < segs.Length; i++)
                    if (segs[i].Length > 0) segs[i] = Uri.EscapeDataString(segs[i]);
                return "file://" + string.Join("/", segs);
            }
        }

        public static string ExtractLocalFilePath(string uriOrPath)
        {
            if (string.IsNullOrWhiteSpace(uriOrPath)) return "";
            string trimmed = uriOrPath.Trim();
            if (trimmed.StartsWith("content://", StringComparison.OrdinalIgnoreCase)) return "";
            if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsFile)
                    return uri.LocalPath;
                return "";
            }
            if (trimmed.Contains("://")) return "";
            return trimmed;
        }

        public static DeviceMediaKind ClassifyFilename(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return DeviceMediaKind.Other;
            string trimmed = name.Trim();
            if (trimmed.StartsWith(".", StringComparison.Ordinal)) return DeviceMediaKind.Other;
            if (RemoteMediaRules.IsVideoFilename(trimmed)) return DeviceMediaKind.Video;
            if (LoungeRules.IsPicture(trimmed)) return DeviceMediaKind.Photo;
            if (LoungeRules.IsMusic(trimmed)) return DeviceMediaKind.Music;
            if (LoungeRules.IsArchive(trimmed)) return DeviceMediaKind.Archive;
            return DeviceMediaKind.Other;
        }

        public static bool IsSupportedMediaFilename(string name) =>
            ClassifyFilename(name) != DeviceMediaKind.Other;

        public static bool IsSubtitleFilename(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string ext = Path.GetExtension(name.Trim());
            return ext.Length > 0 && SubtitleExtensions.Contains(ext);
        }

        public static string NormalizeRelativeFolder(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return "";
            string s = relativePath.Replace('\\', '/').Trim();
            while (s.StartsWith("/", StringComparison.Ordinal)) s = s.Substring(1);
            while (s.EndsWith("/", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 1);
            if (s == "." || s.Length == 0) return "";

            var parts = s.Split('/');
            var clean = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                if (p.Length == 0 || p == "." || p == "..") continue;
                clean.Add(p);
            }
            return string.Join("/", clean);
        }

        public static bool IsExcludedRelativeFolder(string relativeFolder)
        {
            string norm = NormalizeRelativeFolder(relativeFolder);
            if (norm.Length == 0) return false;
            var segments = norm.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                string seg = segments[i];
                if (seg.StartsWith(".", StringComparison.Ordinal)) return true;
                if (seg.Equals("LOST.DIR", StringComparison.OrdinalIgnoreCase) ||
                    seg.Equals("cache", StringComparison.OrdinalIgnoreCase) ||
                    seg.Equals(".thumbnails", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            if (segments[0].Equals("Android", StringComparison.OrdinalIgnoreCase))
            {
                // Allow only ABPlayer's own app-external media directory under Android/data/com.abplayer.vr/files/...
                if (segments.Length >= 5 &&
                    segments[1].Equals("data", StringComparison.OrdinalIgnoreCase) &&
                    segments[2].Equals("com.abplayer.vr", StringComparison.OrdinalIgnoreCase) &&
                    segments[3].Equals("files", StringComparison.OrdinalIgnoreCase) &&
                    (segments[4].Equals(AppMediaSubfolder, StringComparison.OrdinalIgnoreCase) ||
                     segments[4].Equals("Lounge", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
                return true;
            }
            return false;
        }

        public static string FormatFolderSummary(DeviceFolderNode node)
        {
            if (node == null) return "文件夹";
            var parts = new List<string>(4);
            if (node.VideoCount > 0) parts.Add(node.VideoCount + " 视频");
            if (node.PhotoCount > 0) parts.Add(node.PhotoCount + " 图片");
            if (node.MusicCount > 0) parts.Add(node.MusicCount + " 音乐");
            if (node.ArchiveCount > 0) parts.Add(node.ArchiveCount + " 漫画");
            return parts.Count > 0 ? string.Join(" · ", parts) : "文件夹";
        }

        public static string BuildBreadcrumb(string relativeFolder)
        {
            string norm = NormalizeRelativeFolder(relativeFolder);
            if (norm.Length == 0) return "头显本地";
            var segments = norm.Split('/');
            if (segments.Length == 1) return "头显本地  /  " + segments[0];
            return segments[segments.Length - 2] + "  /  " + segments[segments.Length - 1];
        }

        public static string ParentFolder(string relativeFolder)
        {
            string norm = NormalizeRelativeFolder(relativeFolder);
            int slash = norm.LastIndexOf('/');
            return slash <= 0 ? "" : norm.Substring(0, slash);
        }

        /// <summary>
        /// Builds a deduplicated, natural-sorted directory tree from flat scanned device records.
        /// Empty folders are omitted; counts roll up recursively so root folders display accurate summaries.
        /// </summary>
        public static DeviceFolderNode BuildFolderTree(IEnumerable<DeviceMediaRecord> records)
        {
            var root = new DeviceFolderNode { RelativePath = "", Name = "头显本地" };
            var byPath = new Dictionary<string, DeviceFolderNode>(StringComparer.OrdinalIgnoreCase)
            {
                [""] = root
            };
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            DeviceFolderNode GetOrCreateFolder(string relPath)
            {
                if (byPath.TryGetValue(relPath, out var existing)) return existing;
                var segments = relPath.Split('/');
                var cur = root;
                string acc = "";
                for (int i = 0; i < segments.Length; i++)
                {
                    string seg = segments[i];
                    acc = acc.Length == 0 ? seg : acc + "/" + seg;
                    if (!byPath.TryGetValue(acc, out var next))
                    {
                        next = new DeviceFolderNode { RelativePath = acc, Name = seg };
                        byPath[acc] = next;
                        cur.Subfolders.Add(next);
                    }
                    cur = next;
                }
                return cur;
            }

            if (records != null)
            {
                foreach (var rec in records)
                {
                    if (rec == null || string.IsNullOrWhiteSpace(rec.Name)) continue;
                    DeviceMediaKind kind = rec.Kind != DeviceMediaKind.Other
                        ? rec.Kind
                        : ClassifyFilename(rec.Name);
                    if (kind == DeviceMediaKind.Other || kind == DeviceMediaKind.Folder) continue;

                    string folder = NormalizeRelativeFolder(rec.RelativeFolder);
                    if (IsExcludedRelativeFolder(folder)) continue;

                    string dedupKey = rec.StableKey;
                    if (string.IsNullOrEmpty(dedupKey))
                        dedupKey = folder + "/" + rec.Name;
                    if (!seenKeys.Add(dedupKey)) continue;

                    var cloned = new DeviceMediaRecord
                    {
                        Id = rec.Id,
                        Name = rec.Name.Trim(),
                        RelativeFolder = folder,
                        ContentUri = rec.ContentUri ?? "",
                        FilePath = rec.FilePath ?? "",
                        Kind = kind,
                        SizeBytes = Math.Max(0L, rec.SizeBytes),
                        DurationMs = Math.Max(0L, rec.DurationMs),
                        ModifiedEpochSec = Math.Max(0L, rec.ModifiedEpochSec),
                        SidecarLrcUri = rec.SidecarLrcUri ?? "",
                        SidecarLrcPath = rec.SidecarLrcPath ?? ""
                    };

                    var target = GetOrCreateFolder(folder);
                    target.Files.Add(cloned);
                }
            }

            SortAndRollup(root);
            return root;
        }

        static void SortAndRollup(DeviceFolderNode node)
        {
            node.Subfolders.Sort((a, b) => LoungeRules.Natural(a.Name, b.Name));
            node.Files.Sort((a, b) => LoungeRules.Natural(a.Name, b.Name));

            int v = 0, p = 0, m = 0, a = 0;
            for (int i = 0; i < node.Files.Count; i++)
            {
                switch (node.Files[i].Kind)
                {
                    case DeviceMediaKind.Video: v++; break;
                    case DeviceMediaKind.Photo: p++; break;
                    case DeviceMediaKind.Music: m++; break;
                    case DeviceMediaKind.Archive: a++; break;
                }
            }
            for (int i = 0; i < node.Subfolders.Count; i++)
            {
                var child = node.Subfolders[i];
                SortAndRollup(child);
                v += child.VideoCount;
                p += child.PhotoCount;
                m += child.MusicCount;
                a += child.ArchiveCount;
            }
            node.VideoCount = v;
            node.PhotoCount = p;
            node.MusicCount = m;
            node.ArchiveCount = a;
        }

        public static DeviceFolderNode FindFolder(DeviceFolderNode root, string relativeFolder)
        {
            if (root == null) return null;
            string norm = NormalizeRelativeFolder(relativeFolder);
            if (norm.Length == 0) return root;
            var segments = norm.Split('/');
            var cur = root;
            for (int i = 0; i < segments.Length; i++)
            {
                DeviceFolderNode next = null;
                for (int j = 0; j < cur.Subfolders.Count; j++)
                {
                    if (string.Equals(cur.Subfolders[j].Name, segments[i], StringComparison.OrdinalIgnoreCase))
                    {
                        next = cur.Subfolders[j];
                        break;
                    }
                }
                if (next == null) return null;
                cur = next;
            }
            return cur;
        }

        public static string ExternalLocalResumeId(string rawUrl)
        {
            if (!IsLocalDeviceUri(rawUrl)) return "";
            string path = ExtractLocalFilePath(rawUrl);
            if (!string.IsNullOrEmpty(path))
                return "device-ext:path:" + path.ToLowerInvariant();
            return "device-ext:uri:" + rawUrl.Trim();
        }
    }
}
