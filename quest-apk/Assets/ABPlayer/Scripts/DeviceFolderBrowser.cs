using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    internal sealed class DeviceScanResult
    {
        public int PermissionState;
        public string AppMediaDir = "";
        public bool Truncated;
        public string Error = "";
        public DeviceFolderNode Root = new() { RelativePath = "", Name = "头显本地" };
    }

    internal static class DeviceFolderScanner
    {
        // Optional test/editor override directory for automated verification.
        internal static string EditorRootOverride;

        public static int GetPermissionState()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.DeviceMediaBridge");
                return cls.CallStatic<int>("getPermissionState");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[DeviceFolderScanner] getPermissionState failed: " + ex.Message);
                return 0;
            }
#else
            return 3;
#endif
        }

        public static bool RequestMediaPermissions()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.DeviceMediaBridge");
                return cls.CallStatic<bool>("requestMediaPermissions");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[DeviceFolderScanner] requestMediaPermissions failed: " + ex.Message);
                return false;
            }
#else
            return false;
#endif
        }

        public static bool OpenAllFilesAccessSettings()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.DeviceMediaBridge");
                return cls.CallStatic<bool>("openAllFilesAccessSettings");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[DeviceFolderScanner] openAllFilesAccessSettings failed: " + ex.Message);
                return false;
            }
#else
            return false;
#endif
        }

        public static IEnumerator Scan(Action<DeviceScanResult> done)
        {
            string editorRoot = ResolveEditorScanRoot();
            string persistentMedia = Path.Combine(Application.persistentDataPath, DeviceFolderRules.AppMediaSubfolder);
            string loungeRoot = LoungeFiles.ResolvePublicLocalRoot();

            var task = Task.Run(() =>
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                return ScanAndroidWorker();
#else
                return ScanDesktopWorker(editorRoot, persistentMedia, loungeRoot);
#endif
            });

            while (!task.IsCompleted) yield return null;
            if (task.IsFaulted)
            {
                string err = task.Exception?.GetBaseException()?.Message ?? "扫描头显文件失败";
                done?.Invoke(new DeviceScanResult { PermissionState = GetPermissionState(), Error = err });
                yield break;
            }
            done?.Invoke(task.Result ?? new DeviceScanResult { PermissionState = GetPermissionState() });
        }

        static string ResolveEditorScanRoot()
        {
            if (!string.IsNullOrWhiteSpace(EditorRootOverride)) return EditorRootOverride.Trim();
            string env = Environment.GetEnvironmentVariable("ABPLAYER_DEVICE_FOLDER_ROOT");
            return string.IsNullOrWhiteSpace(env) ? "" : env.Trim();
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static DeviceScanResult ScanAndroidWorker()
        {
            AndroidJNI.AttachCurrentThread();
            try
            {
                using var cls = new AndroidJavaClass("com.abplayer.xr.DeviceMediaBridge");
                string raw = cls.CallStatic<string>("scanDeviceMediaJson", DeviceFolderRules.MaxScanEntries);
                return ParseScanJson(raw);
            }
            catch (Exception ex)
            {
                return new DeviceScanResult { Error = "扫描头显文件失败：" + ex.Message };
            }
            finally
            {
                AndroidJNI.DetachCurrentThread();
            }
        }
#endif

        internal static DeviceScanResult ParseScanJson(string raw)
        {
            var result = new DeviceScanResult();
            if (string.IsNullOrWhiteSpace(raw))
            {
                result.Error = "未获取到头显目录结果";
                return result;
            }
            try
            {
                var obj = JObject.Parse(raw);
                result.PermissionState = (int?)obj["permissionState"] ?? 0;
                result.AppMediaDir = (string)obj["appMediaDir"] ?? "";
                result.Truncated = (bool?)obj["truncated"] == true;
                result.Error = (string)obj["error"] ?? "";

                var records = new List<DeviceMediaRecord>();
                if (obj["items"] is JArray arr)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        if (arr[i] is not JObject row) continue;
                        string name = ((string)row["name"] ?? "").Trim();
                        if (string.IsNullOrEmpty(name)) continue;
                        string kindStr = ((string)row["kind"] ?? "").Trim().ToLowerInvariant();
                        var kind = kindStr switch
                        {
                            "video" => DeviceMediaKind.Video,
                            "photo" => DeviceMediaKind.Photo,
                            "music" => DeviceMediaKind.Music,
                            "archive" => DeviceMediaKind.Archive,
                            _ => DeviceFolderRules.ClassifyFilename(name)
                        };
                        if (kind == DeviceMediaKind.Other) continue;

                        records.Add(new DeviceMediaRecord
                        {
                            Id = (string)row["id"] ?? "",
                            Name = name,
                            RelativeFolder = (string)row["folder"] ?? "",
                            ContentUri = (string)row["contentUri"] ?? "",
                            FilePath = (string)row["filePath"] ?? "",
                            Kind = kind,
                            SizeBytes = (long?)row["size"] ?? 0L,
                            DurationMs = (long?)row["durationMs"] ?? 0L,
                            ModifiedEpochSec = (long?)row["modifiedSec"] ?? 0L,
                            SidecarLrcPath = (string)row["lrcPath"] ?? ""
                        });
                    }
                }
                result.Root = DeviceFolderRules.BuildFolderTree(records);
            }
            catch (Exception ex)
            {
                result.Error = "解析头显目录失败：" + ex.Message;
            }
            return result;
        }

        static DeviceScanResult ScanDesktopWorker(string editorRoot, string persistentMedia, string loungeRoot)
        {
            var records = new List<DeviceMediaRecord>();
            var lrcMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool truncated = false;

            void Walk(string rootDir, string prefix, int depth)
            {
                if (truncated || depth > DeviceFolderRules.MaxScanDepth || string.IsNullOrEmpty(rootDir) || !Directory.Exists(rootDir))
                    return;
                IEnumerable<FileSystemInfo> entries;
                try { entries = new DirectoryInfo(rootDir).EnumerateFileSystemInfos(); }
                catch { return; }

                foreach (var entry in entries)
                {
                    if (records.Count >= DeviceFolderRules.MaxScanEntries) { truncated = true; return; }
                    if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0 ||
                        entry.Name.StartsWith(".", StringComparison.Ordinal))
                        continue;

                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        string nextRel = string.IsNullOrEmpty(prefix) ? entry.Name : prefix + "/" + entry.Name;
                        if (!DeviceFolderRules.IsExcludedRelativeFolder(nextRel))
                            Walk(entry.FullName, nextRel, depth + 1);
                        continue;
                    }

                    string ext = Path.GetExtension(entry.Name);
                    if (".lrc".Equals(ext, StringComparison.OrdinalIgnoreCase))
                    {
                        string stem = Path.GetFileNameWithoutExtension(entry.Name);
                        if (!string.IsNullOrEmpty(stem))
                            lrcMap[prefix + "/" + stem] = entry.FullName;
                        continue;
                    }

                    var kind = DeviceFolderRules.ClassifyFilename(entry.Name);
                    if (kind == DeviceMediaKind.Other) continue;
                    long size = 0L;
                    long mod = 0L;
                    try
                    {
                        var fi = (FileInfo)entry;
                        size = fi.Length;
                        mod = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
                    }
                    catch { }

                    records.Add(new DeviceMediaRecord
                    {
                        Id = "f:" + entry.FullName.GetHashCode(),
                        Name = entry.Name,
                        RelativeFolder = prefix,
                        FilePath = entry.FullName,
                        Kind = kind,
                        SizeBytes = size,
                        ModifiedEpochSec = mod
                    });
                }
            }

            if (!string.IsNullOrEmpty(editorRoot) && Directory.Exists(editorRoot))
            {
                Walk(editorRoot, "", 0);
            }
            else
            {
                if (Directory.Exists(persistentMedia)) Walk(persistentMedia, "ABPlayer/Media", 0);
                if (Directory.Exists(loungeRoot)) Walk(loungeRoot, "Download/ABPlayer/Lounge", 0);
            }

            if (lrcMap.Count > 0)
            {
                for (int i = 0; i < records.Count; i++)
                {
                    var r = records[i];
                    if (r.Kind != DeviceMediaKind.Music) continue;
                    string stem = Path.GetFileNameWithoutExtension(r.Name);
                    if (!string.IsNullOrEmpty(stem) && lrcMap.TryGetValue(r.RelativeFolder + "/" + stem, out string lrcPath))
                        r.SidecarLrcPath = lrcPath;
                }
            }

            return new DeviceScanResult
            {
                PermissionState = 3,
                AppMediaDir = persistentMedia,
                Truncated = truncated,
                Root = DeviceFolderRules.BuildFolderTree(records)
            };
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static AndroidJavaClass deviceBridgeClass;
        static IntPtr deviceBridgeClassGlobal = IntPtr.Zero;
        static IntPtr decodeLocalThumbMid = IntPtr.Zero;
        static IntPtr decodeImageMid = IntPtr.Zero;
        static bool deviceBridgeInitAttempted;

        static bool TryGetDeviceBridgeDecodeRefs(out IntPtr cls, out IntPtr thumbMid, out IntPtr imageMid)
        {
            if (!deviceBridgeInitAttempted)
            {
                deviceBridgeInitAttempted = true;
                try
                {
                    deviceBridgeClass = new AndroidJavaClass("com.abplayer.xr.DeviceMediaBridge");
                    IntPtr raw = deviceBridgeClass.GetRawClass();
                    if (raw != IntPtr.Zero)
                    {
                        IntPtr tMid = AndroidJNI.GetStaticMethodID(raw, "decodeLocalThumbnailRgba",
                            "(Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;I)[B");
                        IntPtr iMid = AndroidJNI.GetStaticMethodID(raw, "decodeImageRgba",
                            "(Ljava/lang/String;Ljava/lang/String;I)[B");
                        IntPtr exc = AndroidJNI.ExceptionOccurred();
                        if (exc != IntPtr.Zero)
                        {
                            AndroidJNI.ExceptionClear();
                            AndroidJNI.DeleteLocalRef(exc);
                        }
                        else
                        {
                            deviceBridgeClassGlobal = raw;
                            decodeLocalThumbMid = tMid;
                            decodeImageMid = iMid;
                        }
                    }
                }
                catch { }
            }
            cls = deviceBridgeClassGlobal;
            thumbMid = decodeLocalThumbMid;
            imageMid = decodeImageMid;
            return cls != IntPtr.Zero && (thumbMid != IntPtr.Zero || imageMid != IntPtr.Zero);
        }
#endif

        public static IEnumerator LoadLocalTexture(string contentUri, string filePath, DeviceMediaKind kind, int maxEdge,
            bool thumbnail, Action<Texture2D> done, CancellationToken cancel = default)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!TryGetDeviceBridgeDecodeRefs(out IntPtr cls, out IntPtr thumbMid, out IntPtr imageMid))
            {
                done?.Invoke(null);
                yield break;
            }
            IntPtr mid = thumbnail ? thumbMid : imageMid;
            if (mid == IntPtr.Zero)
            {
                done?.Invoke(null);
                yield break;
            }
            string kindStr = kind == DeviceMediaKind.Video ? "video" : "photo";
            var task = Task.Run(() =>
            {
                if (cancel.IsCancellationRequested) return null;
                AndroidJNI.AttachCurrentThread();
                IntPtr jContent = IntPtr.Zero;
                IntPtr jFile = IntPtr.Zero;
                IntPtr jKind = IntPtr.Zero;
                IntPtr jRes = IntPtr.Zero;
                try
                {
                    jContent = AndroidJNI.NewStringUTF(contentUri ?? "");
                    jFile = AndroidJNI.NewStringUTF(filePath ?? "");
                    if (thumbnail)
                    {
                        jKind = AndroidJNI.NewStringUTF(kindStr);
                        var args = new jvalue[4];
                        args[0].l = jContent;
                        args[1].l = jFile;
                        args[2].l = jKind;
                        args[3].i = maxEdge;
                        jRes = AndroidJNI.CallStaticObjectMethod(cls, mid, args);
                    }
                    else
                    {
                        var args = new jvalue[3];
                        args[0].l = jContent;
                        args[1].l = jFile;
                        args[2].i = maxEdge;
                        jRes = AndroidJNI.CallStaticObjectMethod(cls, mid, args);
                    }
                    IntPtr exc = AndroidJNI.ExceptionOccurred();
                    if (exc != IntPtr.Zero)
                    {
                        AndroidJNI.ExceptionClear();
                        AndroidJNI.DeleteLocalRef(exc);
                        return null;
                    }
                    if (jRes == IntPtr.Zero) return null;
                    return AndroidJNI.FromSByteArray(jRes);
                }
                catch
                {
                    return null;
                }
                finally
                {
                    if (jRes != IntPtr.Zero) AndroidJNI.DeleteLocalRef(jRes);
                    if (jKind != IntPtr.Zero) AndroidJNI.DeleteLocalRef(jKind);
                    if (jFile != IntPtr.Zero) AndroidJNI.DeleteLocalRef(jFile);
                    if (jContent != IntPtr.Zero) AndroidJNI.DeleteLocalRef(jContent);
                    AndroidJNI.DetachCurrentThread();
                }
            });
            while (!task.IsCompleted) yield return null;
            if (cancel.IsCancellationRequested || task.IsFaulted || task.Result == null || task.Result.Length < 12)
            {
                done?.Invoke(null);
                yield break;
            }
            done?.Invoke(CreateTextureFromUnityRgba(task.Result));
#else
            if (kind != DeviceMediaKind.Photo || string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                done?.Invoke(null);
                yield break;
            }
            var task = Task.Run(() =>
            {
                try
                {
                    var fi = new FileInfo(filePath);
                    if (!fi.Exists || fi.Length <= 0 || fi.Length > 32L * 1024L * 1024L) return null;
                    return File.ReadAllBytes(filePath);
                }
                catch { return null; }
            });
            while (!task.IsCompleted) yield return null;
            if (cancel.IsCancellationRequested || task.IsFaulted || task.Result == null || task.Result.Length == 0)
            {
                done?.Invoke(null);
                yield break;
            }
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!tex.LoadImage(task.Result, markNonReadable: true))
            {
                UnityEngine.Object.Destroy(tex);
                done?.Invoke(null);
                yield break;
            }
            tex.wrapMode = TextureWrapMode.Clamp;
            done?.Invoke(tex);
#endif
        }

        static Texture2D CreateTextureFromUnityRgba(sbyte[] packed)
        {
            if (packed == null || packed.Length < 12) return null;
            int w = (byte)packed[0] | ((byte)packed[1] << 8) | ((byte)packed[2] << 16) | ((byte)packed[3] << 24);
            int h = (byte)packed[4] | ((byte)packed[5] << 8) | ((byte)packed[6] << 16) | ((byte)packed[7] << 24);
            long expected = (long)w * h * 4L;
            if (w <= 0 || h <= 0 || expected <= 0L || packed.Length != 8 + expected) return null;
            var raw = new byte[expected];
            Buffer.BlockCopy(packed, 8, raw, 0, (int)expected);
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.LoadRawTextureData(raw);
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
            return tex;
        }
    }

    internal sealed class DeviceFolderBrowser
    {
        const int PageSize = 60;
        const int DevicePhotoIdBase = 1_000_000;

        sealed class Location
        {
            public string RelativePath = "";
            public string Name = "头显本地";
            public int Start;
            public float Scroll;
        }

        readonly Stack<Location> parents = new();
        Location here = new();

        public DeviceFolderNode Root { get; private set; } = new() { RelativePath = "", Name = "头显本地" };
        public int PermissionState { get; private set; }
        public string AppMediaDir { get; private set; } = "";
        public bool Truncated { get; private set; }
        public bool HasScanned { get; private set; }
        public int Total { get; private set; }
        public bool IsRoot => parents.Count == 0 && string.IsNullOrEmpty(here.RelativePath);
        public string CurrentRelativePath => here.RelativePath;
        public bool HasPrevious => here.Start > 0;
        public bool HasNext => Total - here.Start > PageSize;
        public int PageNumber => here.Start / PageSize + 1;
        public int PageCount => 1 + Math.Max(0, Total - 1) / PageSize;
        public string Caption => DeviceFolderRules.BuildBreadcrumb(here.RelativePath);

        public void ApplyScan(DeviceScanResult scan)
        {
            if (scan == null) return;
            Root = scan.Root ?? new DeviceFolderNode { RelativePath = "", Name = "头显本地" };
            PermissionState = scan.PermissionState;
            AppMediaDir = scan.AppMediaDir ?? "";
            Truncated = scan.Truncated;
            HasScanned = true;

            // If current folder disappeared after rescan, walk back to the nearest existing ancestor.
            if (!string.IsNullOrEmpty(here.RelativePath) && DeviceFolderRules.FindFolder(Root, here.RelativePath) == null)
            {
                parents.Clear();
                here = new Location();
            }
        }

        public bool Enter(string relativePath, string name, float scroll)
        {
            string norm = DeviceFolderRules.NormalizeRelativeFolder(relativePath);
            if (string.IsNullOrEmpty(norm)) return false;
            here.Scroll = scroll;
            parents.Push(here);
            here = new Location
            {
                RelativePath = norm,
                Name = string.IsNullOrWhiteSpace(name) ? norm : name.Trim(),
                Start = 0,
                Scroll = 0f
            };
            Total = 0;
            return true;
        }

        public float Up()
        {
            if (parents.Count > 0)
            {
                here = parents.Pop();
            }
            else if (!string.IsNullOrEmpty(here.RelativePath))
            {
                string parent = DeviceFolderRules.ParentFolder(here.RelativePath);
                here = new Location { RelativePath = parent, Name = string.IsNullOrEmpty(parent) ? "头显本地" : Path.GetFileName(parent) };
            }
            Total = 0;
            return here.Scroll;
        }

        public void ResetToRoot()
        {
            parents.Clear();
            here = new Location();
            Total = 0;
        }

        public bool ChangePage(int direction)
        {
            if (direction < 0 && HasPrevious) { here.Start = Math.Max(0, here.Start - PageSize); return true; }
            if (direction > 0 && HasNext) { here.Start += PageSize; return true; }
            return false;
        }

        public DeviceFolderNode CurrentNode => DeviceFolderRules.FindFolder(Root, here.RelativePath) ?? Root;

        public List<CatalogMedia> BuildCurrentPageItems(out DeviceFolderNode activeNode)
        {
            activeNode = CurrentNode;
            var all = new List<CatalogMedia>(activeNode.Subfolders.Count + activeNode.Files.Count);

            for (int i = 0; i < activeNode.Subfolders.Count; i++)
            {
                var sub = activeNode.Subfolders[i];
                all.Add(new CatalogMedia
                {
                    Source = DeviceFolderRules.SourceId,
                    Group = DeviceFolderRules.FolderGroup,
                    Value = sub.RelativePath,
                    Uri = "device-folder:" + sub.RelativePath,
                    Title = sub.Name,
                    Author = DeviceFolderRules.FormatFolderSummary(sub),
                    DeviceKind = DeviceMediaKind.Folder
                });
            }

            int photoSeq = 0;
            for (int i = 0; i < activeNode.Files.Count; i++)
            {
                var rec = activeNode.Files[i];
                string playUri = rec.PlayUri;
                if (string.IsNullOrEmpty(playUri)) continue;
                string proj = "flat", layout = "mono";
                bool vr = rec.Kind == DeviceMediaKind.Video &&
                    RemoteMediaRules.TryDetectVrAndStereoFromFilename(rec.Name, out proj, out layout);
                int photoId = rec.Kind == DeviceMediaKind.Photo ? (DevicePhotoIdBase + (++photoSeq)) : 0;
                all.Add(new CatalogMedia
                {
                    Source = DeviceFolderRules.SourceId,
                    Uri = playUri,
                    Value = playUri,
                    Title = rec.Name,
                    Author = string.IsNullOrEmpty(rec.RelativeFolder) ? "头显本地" : rec.RelativeFolder,
                    FileBytes = rec.SizeBytes,
                    Duration = rec.DurationMs > 0L ? rec.DurationMs / 1000f : 0f,
                    Projection = vr ? proj : "flat",
                    Layout = vr ? layout : "mono",
                    Native = vr && (layout == "sbs" || layout == "tb"),
                    PhotoId = photoId,
                    DeviceKind = rec.Kind,
                    DeviceFilePath = rec.FilePath,
                    DeviceContentUri = rec.ContentUri,
                    DeviceLrcPath = rec.SidecarLrcPath
                });
            }

            Total = all.Count;
            if (here.Start >= Total && Total > 0)
                here.Start = ((Total - 1) / PageSize) * PageSize;
            else if (Total == 0)
                here.Start = 0;

            int count = Math.Min(PageSize, Math.Max(0, Total - here.Start));
            return count == all.Count && here.Start == 0 ? all : all.GetRange(here.Start, count);
        }

        public List<CatalogMedia> GetAllCurrentFolderMediaByKind(DeviceMediaKind kind)
        {
            var activeNode = CurrentNode;
            var list = new List<CatalogMedia>();
            int photoSeq = 0;
            for (int i = 0; i < activeNode.Files.Count; i++)
            {
                var rec = activeNode.Files[i];
                int photoId = rec.Kind == DeviceMediaKind.Photo ? (DevicePhotoIdBase + (++photoSeq)) : 0;
                if (rec.Kind != kind) continue;
                string playUri = rec.PlayUri;
                if (string.IsNullOrEmpty(playUri)) continue;
                string proj = "flat", layout = "mono";
                bool vr = rec.Kind == DeviceMediaKind.Video &&
                    RemoteMediaRules.TryDetectVrAndStereoFromFilename(rec.Name, out proj, out layout);
                list.Add(new CatalogMedia
                {
                    Source = DeviceFolderRules.SourceId,
                    Uri = playUri,
                    Value = playUri,
                    Title = rec.Name,
                    Author = string.IsNullOrEmpty(rec.RelativeFolder) ? "头显本地" : rec.RelativeFolder,
                    FileBytes = rec.SizeBytes,
                    Duration = rec.DurationMs > 0L ? rec.DurationMs / 1000f : 0f,
                    Projection = vr ? proj : "flat",
                    Layout = vr ? layout : "mono",
                    Native = vr && (layout == "sbs" || layout == "tb"),
                    PhotoId = photoId,
                    DeviceKind = rec.Kind,
                    DeviceFilePath = rec.FilePath,
                    DeviceContentUri = rec.ContentUri,
                    DeviceLrcPath = rec.SidecarLrcPath
                });
            }
            return list;
        }

        public string EmptyMessage()
        {
            if (PermissionState == 0)
                return "需要存储权限以收录头显中的视频、图片、音乐与漫画\n点击下方「授权访问头显影音」后即可按文件夹浏览并支持连播与断点续播";
            if (!IsRoot)
                return "这个文件夹中没有可播放的视频、图片、音乐或漫画";
            return "暂未在头显中找到影音文件\n可将视频、图片、音乐或漫画放入 Movies / Download / Pictures / Music 等目录后点击刷新";
        }
    }
}
