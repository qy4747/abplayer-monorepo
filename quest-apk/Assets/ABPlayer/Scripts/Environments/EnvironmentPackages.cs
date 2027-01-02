using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace ABPlayer
{
    // Only the copy in the APK is authoritative for scene IDs, unity/protocol
    // compatibility and bundled catalog layout. Official external .abscene files
    // are validated by bundle header rather than pinned to an APK-fixed hash so
    // updated scene packs can be hot-replaced without rebuilding the APK.
    [Serializable]
    public sealed class ScenePackCatalog
    {
        public const string ResourceName = "ABPlayerSceneCatalog";
        public const int Version = 1;
        public const int DefaultProtocolVersion = 2;
        public int protocol_version, scene_protocol_version;
        public int creator_package_version;
        public bool root_scene_packages;
        public bool flexible_scene_paths;
        public string android_package, apk_version, unity_version, platform;
        public Scene[] scenes;

        public static bool IsSupportedPlatform(string value) =>
            value == "quest-android" || value == "android-xr";

        [Serializable]
        public sealed class Scene
        {
            public string id, title, sha256;
            public bool external;
            [NonSerialized] public bool creator;
            [NonSerialized] public long bundleOffset;
            [NonSerialized] public string bundleFile;
            public long bytes;
        }

        public static string Digest(string path) => SceneKit.ScenePackage.Digest(path);

        internal static string BundlePath(string root, string id, string title, string creatorFile,
            long expectedBytes = 0, string expectedSha256 = null)
        {
            if (!string.IsNullOrEmpty(creatorFile)) return Path.Combine(root, creatorFile);
            var resolved = ScenePackageDiscovery.ResolveOfficialFile(
                root,
                null,
                new OfficialSceneDescriptor(id, title, expectedBytes, expectedSha256));
            if (resolved.HasValue) return resolved.Value.FullPath;
            return Path.Combine(root, id + ".abscene");
        }

        public static bool HasUnityFSHeader(string path)
        {
            using var input = File.OpenRead(path);
            byte[] header = new byte[8];
            int read = 0;
            while (read < header.Length)
            {
                int n = input.Read(header, read, header.Length - read);
                if (n <= 0) return false;
                read += n;
            }
            return header[0] == (byte)'U' && header[1] == (byte)'n' && header[2] == (byte)'i' &&
                header[3] == (byte)'t' && header[4] == (byte)'y' && header[5] == (byte)'F' &&
                header[6] == (byte)'S' && header[7] == 0;
        }
    }

    public enum SceneAvailability { Ready, Hidden, Missing, Transferring, Invalid }

    public sealed class EnvironmentPackages
    {
        readonly string verifyCachePath;

        [Serializable]
        sealed class VerifyCacheFile
        {
            public int version = 1;
            public VerifyCacheEntry[] entries = Array.Empty<VerifyCacheEntry>();
        }

        [Serializable]
        sealed class VerifyCacheEntry
        {
            public string id;
            public string name;
            public long modified;
            public long length;
            public long offset;
            public long bytes;
            public string sha256;
            public bool valid;
        }

        public readonly string Root;
        readonly ScenePackCatalog manifest;
        readonly Dictionary<string, (long modified, long length, string name, long offset, long bytes, string sha256, bool valid)> hashes = new();
        Dictionary<string, (SceneAvailability state, int percent, long modified, long length, string file)> states = new();
        readonly Dictionary<string, string> resolvedFiles = new(StringComparer.Ordinal);
        readonly HashSet<string> replaced = new();
        readonly HashSet<string> tuningChanged = new();
        Dictionary<string, (long modified, long length)> tuningStamps = new();
        Task<(Dictionary<string, (SceneAvailability state, int percent, long modified, long length, string file)> states, string creatorStamp, Dictionary<string, (long modified, long length)> tuningSnapshot, bool isFullScan)> pending;
        string lastCreatorStamp;
        string priorityId;
        bool refreshCatalog;
        float nextRead;
        public bool Scanned { get; private set; }

#if ABPLAYER_PICO
        bool rescan;

        internal void RequestRefresh() => rescan = true;

        internal void SetHidden(string id, bool hide)
        {
            if (!ScenePackageDiscovery.IsValidDynamicId(id) ||
                !Array.Exists(manifest.scenes, s => s.id == id) ||
                (File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0 ||
                Status(id) != (hide ? SceneAvailability.Ready : SceneAvailability.Hidden))
                throw new InvalidOperationException("场景状态已变，请刷新");
            string marker = Path.Combine(Root, id + ".hidden");
            if (hide) File.Open(marker, FileMode.CreateNew, FileAccess.Write).Dispose();
            else File.Delete(marker);
            RequestRefresh();
        }

        internal string PackageFile(string id) =>
            // Until the full scan finishes, another scene could still reference this file.
            Scanned && states.TryGetValue(id, out var item) && item.state == SceneAvailability.Ready ? item.file : null;

        internal void DeletePackage(string id, string confirmedFile)
        {
            if (!ScenePackageDiscovery.IsValidDynamicId(id) || string.IsNullOrEmpty(confirmedFile) || confirmedFile != PackageFile(id) ||
                !Array.Exists(manifest.scenes, s => s.id == id && s.external) ||
                (File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("场景包已变，请刷新");
            var entry = states[id];
            foreach (var other in states)
                if (other.Key != id && other.Value.file == confirmedFile)
                    throw new InvalidOperationException("多个场景共用此文件，请在电脑上管理");
            // Only remove the scanned file, never a guessed ID path or an adjacent manifest.
            foreach (var file in ScenePackageDiscovery.EnumeratePackages(Root))
            {
                if (file.RelativePath != confirmedFile || file.Length != entry.length ||
                    file.LastWriteUtcTicks != entry.modified) continue;
                File.Delete(file.FullPath);
                replaced.Add(id);
                RequestRefresh();
                return;
            }
            throw new InvalidOperationException("文件已移动或更新，请刷新后重新确认");
        }
#endif

        public EnvironmentPackages(string root, ScenePackCatalog manifest)
        {
            Root = root;
            this.manifest = manifest;
            // Never trust a verification result supplied alongside an imported scene.
            verifyCachePath = Path.Combine(Application.isEditor ? root : Application.temporaryCachePath, ".creator_verify_cache.json");
            LoadVerifyCache();
            lastCreatorStamp = ComputeCreatorStamp();
            tuningStamps = ScanTuningFiles();
            foreach (var entry in manifest.scenes)
                if (entry.external) states[entry.id] = (SceneAvailability.Missing, 0, 0, 0, "");
                else if (File.Exists(Path.Combine(root, entry.id + ".hidden")))
                    states[entry.id] = (SceneAvailability.Hidden, 0, 0, 0, "");
        }

        void LoadVerifyCache()
        {
            try
            {
                if (!File.Exists(verifyCachePath)) return;
                var parsed = JsonUtility.FromJson<VerifyCacheFile>(File.ReadAllText(verifyCachePath, Encoding.UTF8));
                if (parsed == null || parsed.version != 1 || parsed.entries == null) return;
                foreach (var e in parsed.entries)
                {
                    if (e == null || string.IsNullOrEmpty(e.id) || string.IsNullOrEmpty(e.name) ||
                        string.IsNullOrEmpty(e.sha256) || e.length != e.offset + e.bytes) continue;
                    hashes[e.id] = (e.modified, e.length, e.name, e.offset, e.bytes, e.sha256 ?? "", e.valid);
                }
            }
            catch { }
        }

        void SaveVerifyCache()
        {
            try
            {
                var list = new List<VerifyCacheEntry>(hashes.Count);
                foreach (var kv in hashes)
                {
                    var v = kv.Value;
                    if (v.offset <= 0) continue;
                    list.Add(new VerifyCacheEntry
                    {
                        id = kv.Key,
                        name = v.name,
                        modified = v.modified,
                        length = v.length,
                        offset = v.offset,
                        bytes = v.bytes,
                        sha256 = v.sha256,
                        valid = v.valid
                    });
                }
                string tmp = verifyCachePath + ".new";
                File.WriteAllText(tmp, JsonUtility.ToJson(new VerifyCacheFile { version = 1, entries = list.ToArray() }), new UTF8Encoding(false));
                if (File.Exists(verifyCachePath)) File.Replace(tmp, verifyCachePath, null);
                else File.Move(tmp, verifyCachePath);
            }
            catch { }
        }

        List<OfficialSceneDescriptor> BuildOfficialDescriptors()
        {
            var officialScenes = new List<OfficialSceneDescriptor>();
            if (manifest?.scenes == null) return officialScenes;
            foreach (var entry in manifest.scenes)
            {
                if (entry != null && !entry.creator && entry.external)
                    officialScenes.Add(new OfficialSceneDescriptor(entry.id, entry.title, entry.bytes, entry.sha256));
            }
            return officialScenes;
        }

        /// <summary>
        /// Called once during startup before any background Tick starts. If the saved external scene
        /// already has a verified cache hit (or official UnityFS header), marks it Ready immediately
        /// so the app can load it on Frame 1; otherwise marks it as the priority target to verify first.
        /// </summary>
        public bool TryPreparePriorityStartup(string sceneId)
        {
            if (string.IsNullOrEmpty(sceneId) || manifest?.scenes == null) return false;
            ScenePackCatalog.Scene target = null;
            foreach (var entry in manifest.scenes)
            {
                if (entry != null && entry.id == sceneId) { target = entry; break; }
            }
            if (target == null || !target.external) return false;
#if ABPLAYER_PICO
            if (File.Exists(Path.Combine(Root, sceneId + ".hidden"))) return false;
#endif

            bool dirty = false;
            var item = EvaluateEntry(target, null, target.creator ? null : BuildOfficialDescriptors(),
                null, null, ref dirty, cacheOnly: true);
            if (item.state != SceneAvailability.Ready) return false;
            states[sceneId] = item;
            resolvedFiles[sceneId] = item.file;
            return true;
        }

        internal static EnvironmentPackages Open(ref VirtualEnvironmentCatalog catalog)
        {
#if !UNITY_EDITOR
            try
            {
                var asset = Resources.Load<TextAsset>(ScenePackCatalog.ResourceName);
                ScenePackCatalog index = null;
                if (asset)
                {
                    index = JsonUtility.FromJson<ScenePackCatalog>(asset.text);
                    if (index == null || index.scenes == null || index.scene_protocol_version != ScenePackCatalog.Version ||
                        index.unity_version != Application.unityVersion || index.android_package != Application.identifier ||
                        index.apk_version != Application.version || !ScenePackCatalog.IsSupportedPlatform(index.platform))
                        throw new InvalidDataException("Wrong or missing APK scene catalog");
                }
                else
                {
                    var builtIns = new List<ScenePackCatalog.Scene>();
                    if (catalog)
                    {
                        foreach (var scene in catalog.GetOrderedEntries())
                        {
                            if (!scene || scene.isPassthrough) continue;
                            builtIns.Add(new ScenePackCatalog.Scene
                            {
                                id = scene.id,
                                title = scene.displayName,
                                external = scene.IsExternal
                            });
                        }
                    }
                    index = new ScenePackCatalog
                    {
                        protocol_version = ScenePackCatalog.DefaultProtocolVersion,
                        scene_protocol_version = ScenePackCatalog.Version,
                        creator_package_version = SceneKit.ScenePackage.Version,
                        android_package = Application.identifier,
                        apk_version = Application.version,
                        unity_version = Application.unityVersion,
                        platform = "android-xr",
                        scenes = builtIns.ToArray()
                    };
                }
                index.root_scene_packages = true;
                index.flexible_scene_paths = true;
                string catalogJson = JsonUtility.ToJson(index, true);
                var root = Path.Combine(Application.persistentDataPath, "ABPlayerScenes");
                Directory.CreateDirectory(root);
                try { Directory.CreateDirectory(Path.Combine(root, SceneKit.SceneManifest.Folder)); }
                catch (IOException e) { Debug.LogWarning("[Scene Kit] Cannot create Creators: " + e.Message); }
                string file = Path.Combine(root, "catalog.json");
                if (!File.Exists(file) || File.ReadAllText(file) != catalogJson)
                {
                    File.WriteAllText(file + ".new", catalogJson, new UTF8Encoding(false));
                    if (File.Exists(file)) File.Replace(file + ".new", file, null);
                    else File.Move(file + ".new", file);
                }
                catalog = CreatorScenes.Discover(root, catalog, index);
                return new EnvironmentPackages(root, index);
            }
            catch (Exception e) { Debug.LogWarning("[ABPlayerEnv] " + e.Message); }
#endif
            return null;
        }

        public SceneAvailability Status(string id) => states.TryGetValue(id, out var entry) ? entry.state : SceneAvailability.Ready;
        public int Percent(string id) => states.TryGetValue(id, out var entry) ? entry.percent : 0;

        public string ResolveBundlePath(VirtualEnvironmentDescriptor descriptor)
        {
            if (!descriptor || string.IsNullOrEmpty(Root)) return null;
            if (descriptor.Creator != null && !string.IsNullOrEmpty(descriptor.Creator.bundleFile))
                return Path.Combine(Root, descriptor.Creator.bundleFile);
            if (!string.IsNullOrEmpty(descriptor.id) &&
                resolvedFiles.TryGetValue(descriptor.id, out var rel) && !string.IsNullOrEmpty(rel))
                return Path.Combine(Root, rel);
            long expectedBytes = 0;
            string expectedSha = null;
            if (manifest?.scenes != null)
            {
                foreach (var entry in manifest.scenes)
                {
                    if (entry != null && !entry.creator && entry.id == descriptor.id)
                    {
                        expectedBytes = entry.bytes;
                        expectedSha = entry.sha256;
                        break;
                    }
                }
            }
            return ScenePackCatalog.BundlePath(Root, descriptor.id, descriptor.displayName,
                descriptor.Creator?.bundleFile, expectedBytes, expectedSha);
        }

        string ComputeCreatorStamp()
        {
            try
            {
                var scanned = ScenePackageDiscovery.EnumeratePackages(Root);
                var list = new List<string>(scanned.Count);
                for (int i = 0; i < scanned.Count; i++)
                {
                    var item = scanned[i];
                    var bfi = new FileInfo(Path.ChangeExtension(item.FullPath, ".json"));
                    list.Add(item.NormalizedPath + ":" + item.LastWriteUtcTicks + ":" + item.Length + ":" +
                        (bfi.Exists ? bfi.LastWriteTimeUtc.Ticks + ":" + bfi.Length : "0"));
                }
                list.Sort(StringComparer.Ordinal);
                return string.Join("|", list);
            }
            catch { return lastCreatorStamp ?? ""; }
        }

        public Dictionary<string, (long modified, long length)> ScanTuningFiles()
        {
            var result = new Dictionary<string, (long modified, long length)>(StringComparer.Ordinal);
            void Collect(string folder, bool creatorFolder)
            {
                if (!Directory.Exists(folder)) return;
                try
                {
                    int seen = 0;
                    foreach (var path in Directory.EnumerateFiles(folder, "*" + VenueTuning.SidecarSuffix))
                    {
                        if (++seen > 64) break;
                        string file = Path.GetFileName(path);
                        if (file.Length <= VenueTuning.SidecarSuffix.Length) continue;
                        string id = file.Substring(0, file.Length - VenueTuning.SidecarSuffix.Length);
                        bool isCreatorId = id.StartsWith("user-", StringComparison.Ordinal);
                        if (isCreatorId != creatorFolder) continue;
                        var fi = new FileInfo(path);
                        if (fi.Exists) result[id] = (fi.LastWriteTimeUtc.Ticks, fi.Length);
                    }
                }
                catch { }
            }
            Collect(Root, false);
            Collect(Path.Combine(Root, SceneKit.SceneManifest.Folder), true);
            return result;
        }

        public bool ApplyTuningSnapshot(Dictionary<string, (long modified, long length)> snapshot)
        {
            bool changed = false;
            foreach (var kv in snapshot)
            {
                if (!tuningStamps.TryGetValue(kv.Key, out var prev) || prev != kv.Value)
                {
                    tuningChanged.Add(kv.Key);
                    changed = true;
                }
            }
            foreach (var kv in tuningStamps)
            {
                if (!snapshot.ContainsKey(kv.Key))
                {
                    tuningChanged.Add(kv.Key);
                    changed = true;
                }
            }
            tuningStamps = snapshot;
            return changed;
        }

        public bool TakeTuningChanged(HashSet<string> target)
        {
            target.Clear();
            if (tuningChanged.Count == 0) return false;
            target.UnionWith(tuningChanged);
            tuningChanged.Clear();
            return true;
        }

        // Poll off the render thread. Only hash creator files on first sight or when modified.
        public bool Tick(float now, bool pickerOpen, ref VirtualEnvironmentCatalog catalog)
        {
            if (pending == null)
            {
#if ABPLAYER_PICO
                if (rescan)
                {
                    rescan = false;
                    priorityId = lastCreatorStamp = null;
                    nextRead = now;
                    refreshCatalog = true;
                }
#endif
                if (!string.IsNullOrEmpty(priorityId))
                {
                    string target = priorityId;
                    priorityId = null;
                    var baseStates = new Dictionary<string, (SceneAvailability state, int percent, long modified, long length, string file)>(states);
                    pending = Task.Run(() => (ScanSingle(target, baseStates), lastCreatorStamp, tuningStamps, false));
                    return false;
                }
                if (now >= nextRead)
                    pending = Task.Run(() => (Scan(), ComputeCreatorStamp(), ScanTuningFiles(), true));
                return false;
            }
            if (!pending.IsCompleted) return false;
            var task = pending;
            pending = null;
            if (task.IsFaulted)
            {
                nextRead = now + (pickerOpen ? .25f : 1.5f);
                Debug.LogWarning("[ABPlayerEnv] Scene refresh failed: " + task.Exception.GetBaseException().Message);
                return false;
            }
#if ABPLAYER_PICO
            if (rescan) return false; // This snapshot predates an explicit refresh or file change.
#endif
            bool changed = refreshCatalog;
            refreshCatalog = false;
            var (snapshot, creatorStamp, tuningSnapshot, isFullScan) = task.Result;
            nextRead = isFullScan ? now + (pickerOpen ? .25f : 1.5f) : now;
            if (isFullScan && !string.Equals(creatorStamp, lastCreatorStamp, StringComparison.Ordinal))
            {
                lastCreatorStamp = creatorStamp;
                if (CreatorScenes.Sync(Root, ref catalog, manifest, replaced))
                {
                    foreach (var id in replaced) hashes.Remove(id);
                    // A new header may have changed the payload offset. Validate
                    // against the new catalog off the render thread before publishing.
                    refreshCatalog = true;
                    nextRead = now;
                    return false;
                }
            }
            if (Apply(snapshot, isFullScan)) changed = true;
            if (isFullScan && ApplyTuningSnapshot(tuningSnapshot)) changed = true;
            return changed;
        }

        public bool TakeReplaced(HashSet<string> target)
        {
            target.Clear();
            if (replaced.Count == 0) return false;
            target.UnionWith(replaced);
            replaced.Clear();
            return true;
        }

        public bool Apply(Dictionary<string, (SceneAvailability state, int percent, long modified, long length, string file)> snapshot, bool markScanned = true)
        {
            bool changed = (markScanned && !Scanned) || snapshot.Count != states.Count;
            bool wasScanned = Scanned;
            if (markScanned) Scanned = true;
            resolvedFiles.Clear();
            foreach (var item in snapshot)
            {
                if (item.Value.state == SceneAvailability.Ready && !string.IsNullOrEmpty(item.Value.file))
                    resolvedFiles[item.Key] = item.Value.file;
                if (!states.TryGetValue(item.Key, out var old) || old != item.Value)
                {
                    changed = true;
                    if (wasScanned && old.state == SceneAvailability.Ready && item.Value.state == SceneAvailability.Ready &&
                        (old.modified != item.Value.modified || old.length != item.Value.length ||
                         !string.Equals(old.file, item.Value.file, StringComparison.Ordinal)))
                        replaced.Add(item.Key);
                }
            }
            states = snapshot;
            return changed;
        }

        (SceneAvailability state, int percent, long modified, long length, string file) EvaluateEntry(
            ScenePackCatalog.Scene entry,
            IReadOnlyList<DiscoveredPackageFile> officialOrdered,
            IReadOnlyList<OfficialSceneDescriptor> officialScenes,
            Dictionary<string, PackageHeaderKind> headerCache,
            Dictionary<string, string> shaCache,
            ref bool cacheDirty, bool cacheOnly = false)
        {
            var path = entry.creator ? Path.Combine(Root, SceneKit.SceneManifest.Folder, entry.id) : Path.Combine(Root, entry.id);
            string relFile = "";
            string normalizedKey = "";
            FileInfo final = null;
            if (entry.creator)
            {
                relFile = entry.bundleFile ?? Path.Combine(SceneKit.SceneManifest.Folder, entry.id + ".abscene");
                normalizedKey = DiscoveredPackageFile.NormalizeRelativePath(relFile);
                final = new FileInfo(Path.Combine(Root, relFile));
            }
            else
            {
                var resolved = ScenePackageDiscovery.ResolveOfficialFile(
                    Root,
                    officialOrdered,
                    new OfficialSceneDescriptor(entry.id, entry.title, entry.bytes, entry.sha256),
                    officialScenes,
                    headerCache,
                    shaCache);
                if (resolved.HasValue)
                {
                    relFile = resolved.Value.RelativePath;
                    normalizedKey = resolved.Value.NormalizedPath;
                    final = new FileInfo(resolved.Value.FullPath);
                }
            }
            var part = new FileInfo(path + ".part");
            var state = SceneAvailability.Missing;
            long stamp = 0, length = 0;
            if (final != null && final.Exists)
            {
                stamp = final.LastWriteTimeUtc.Ticks;
                length = final.Length;
                string expectedHash = entry.sha256 ?? "";
                if (!hashes.TryGetValue(entry.id, out var cached) || cached.modified != stamp ||
                    cached.length != length || cached.name != normalizedKey ||
                    cached.offset != entry.bundleOffset || cached.bytes != entry.bytes ||
                    !string.Equals(cached.sha256, expectedHash, StringComparison.Ordinal))
                {
                    if (cacheOnly && entry.creator)
                    {
                        priorityId = entry.id;
                        return (SceneAvailability.Missing, 0, stamp, length, "");
                    }
                    bool valid = entry.creator
                        ? length == entry.bundleOffset + entry.bytes &&
                          SceneKit.ScenePackage.Digest(final.FullName, entry.bundleOffset) == entry.sha256
                        : length >= 8 && length <= SceneKit.SceneManifest.MaxBytes && ScenePackCatalog.HasUnityFSHeader(final.FullName);
                    hashes[entry.id] = cached = (stamp, length, normalizedKey, entry.bundleOffset, entry.bytes, expectedHash, valid);
                    if (entry.creator) cacheDirty = true;
                }
                state = cached.valid ? SceneAvailability.Ready : SceneAvailability.Invalid;
            }
            else if (!cacheOnly && hashes.Remove(entry.id) && entry.creator)
            {
                cacheDirty = true;
            }
            int percent = 0;
            if (state != SceneAvailability.Ready && part.Exists &&
                DateTime.UtcNow - part.LastWriteTimeUtc < TimeSpan.FromSeconds(45))
            {
                state = SceneAvailability.Transferring;
                percent = entry.bytes > 0 ? (int)Math.Min(99L, part.Length * 100L / entry.bytes) : 0;
            }
#if ABPLAYER_PICO
            if (state == SceneAvailability.Ready && File.Exists(Path.Combine(Root, entry.id + ".hidden")))
                return (SceneAvailability.Hidden, 0, stamp, length, relFile);
#endif
            return (state, percent, stamp, length, state == SceneAvailability.Ready ? relFile : "");
        }

        Dictionary<string, (SceneAvailability state, int percent, long modified, long length, string file)> ScanSingle(
            string targetId,
            Dictionary<string, (SceneAvailability state, int percent, long modified, long length, string file)> baseStates)
        {
            bool cacheDirty = false;
            foreach (var entry in manifest.scenes)
            {
                if (entry == null || entry.id != targetId || !entry.external) continue;
                var officialScenes = entry.creator ? null : BuildOfficialDescriptors();
                baseStates[entry.id] = EvaluateEntry(entry, null, officialScenes, null, null, ref cacheDirty);
                break;
            }
            if (cacheDirty) SaveVerifyCache();
            return baseStates;
        }

        public Dictionary<string, (SceneAvailability state, int percent, long modified, long length, string file)> Scan()
        {
            var result = new Dictionary<string, (SceneAvailability, int, long, long, string)>();
            var scanned = ScenePackageDiscovery.EnumeratePackages(Root);
            var officialOrdered = ScenePackageDiscovery.OrderForOfficialDiscovery(scanned);
            var headerCache = new Dictionary<string, PackageHeaderKind>(StringComparer.Ordinal);
            var shaCache = new Dictionary<string, string>(StringComparer.Ordinal);
            var officialScenes = BuildOfficialDescriptors();
            bool cacheDirty = false;
            foreach (var entry in manifest.scenes)
            {
                var path = entry.creator ? Path.Combine(Root, SceneKit.SceneManifest.Folder, entry.id) : Path.Combine(Root, entry.id);
                if (!entry.external)
                {
                    if (File.Exists(path + ".hidden")) result.Add(entry.id, (SceneAvailability.Hidden, 0, 0, 0, ""));
                    continue;
                }
                var item = EvaluateEntry(entry, officialOrdered, officialScenes, headerCache, shaCache, ref cacheDirty);
                result.Add(entry.id, item);
            }
            if (cacheDirty) SaveVerifyCache();
            return result;
        }
    }
}
