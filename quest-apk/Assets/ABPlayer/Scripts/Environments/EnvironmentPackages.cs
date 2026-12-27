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

        internal static string BundlePath(string root, string id, string title, string creatorFile)
        {
            if (!string.IsNullOrEmpty(creatorFile)) return Path.Combine(root, creatorFile);
            var canonical = Path.Combine(root, id + ".abscene");
            if (!SceneKit.ScenePackage.HasChineseTitle(title) ||
                title.Contains('/') || title.Contains('\\') || title.Contains(':')) return canonical;
            var named = Path.Combine(root, title + ".abscene");
            var file = new FileInfo(canonical);
            return (!file.Exists || file.Length == 0) && File.Exists(named) ? named : canonical;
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
        public readonly string Root;
        readonly ScenePackCatalog manifest;
        readonly Dictionary<string, (long modified, long length, string name, bool valid)> hashes = new();
        Dictionary<string, (SceneAvailability state, int percent, long modified, long length)> states = new();
        readonly HashSet<string> replaced = new();
        readonly HashSet<string> tuningChanged = new();
        Dictionary<string, (long modified, long length)> tuningStamps = new();
        Task<(Dictionary<string, (SceneAvailability state, int percent, long modified, long length)> states, string creatorStamp, Dictionary<string, (long modified, long length)> tuningSnapshot)> pending;
        string lastCreatorStamp;
        bool refreshCatalog;
        float nextRead;
        public bool Scanned { get; private set; }

        public EnvironmentPackages(string root, ScenePackCatalog manifest)
        {
            Root = root;
            this.manifest = manifest;
            lastCreatorStamp = ComputeCreatorStamp();
            tuningStamps = ScanTuningFiles();
            foreach (var entry in manifest.scenes)
                if (entry.external) states[entry.id] = (SceneAvailability.Missing, 0, 0, 0);
                else if (File.Exists(Path.Combine(root, entry.id + ".hidden")))
                    states[entry.id] = (SceneAvailability.Hidden, 0, 0, 0);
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

        string ComputeCreatorStamp()
        {
            try
            {
                var list = new List<string>();
                foreach (var file in CreatorScenes.PackageFiles(Root, manifest))
                {
                    var path = Path.Combine(Root, file);
                    var fi = new FileInfo(path);
                    var bfi = new FileInfo(Path.ChangeExtension(path, ".json"));
                    list.Add(file + ":" + fi.LastWriteTimeUtc.Ticks + ":" + fi.Length + ":" +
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

        // Poll off the render thread. Only rehash files that appeared or changed.
        public bool Tick(float now, bool pickerOpen, ref VirtualEnvironmentCatalog catalog)
        {
            if (pending == null)
            {
                if (now >= nextRead)
                    pending = Task.Run(() => (Scan(), ComputeCreatorStamp(), ScanTuningFiles()));
                return false;
            }
            if (!pending.IsCompleted) return false;
            var task = pending;
            pending = null;
            nextRead = now + (pickerOpen ? .25f : 1.5f);
            if (task.IsFaulted)
            {
                Debug.LogWarning("[ABPlayerEnv] Scene refresh failed: " + task.Exception.GetBaseException().Message);
                return false;
            }
            bool changed = refreshCatalog;
            refreshCatalog = false;
            var (snapshot, creatorStamp, tuningSnapshot) = task.Result;
            if (!string.Equals(creatorStamp, lastCreatorStamp, StringComparison.Ordinal))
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
            if (Apply(snapshot)) changed = true;
            if (ApplyTuningSnapshot(tuningSnapshot)) changed = true;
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

        public bool Apply(Dictionary<string, (SceneAvailability state, int percent, long modified, long length)> snapshot)
        {
            bool changed = !Scanned || snapshot.Count != states.Count;
            bool wasScanned = Scanned;
            Scanned = true;
            foreach (var item in snapshot)
            {
                if (!states.TryGetValue(item.Key, out var old) || old != item.Value)
                {
                    changed = true;
                    if (wasScanned && old.state == SceneAvailability.Ready && item.Value.state == SceneAvailability.Ready &&
                        (old.modified != item.Value.modified || old.length != item.Value.length))
                        replaced.Add(item.Key);
                }
            }
            states = snapshot;
            return changed;
        }

        public Dictionary<string, (SceneAvailability state, int percent, long modified, long length)> Scan()
        {
            var result = new Dictionary<string, (SceneAvailability, int, long, long)>();
            foreach (var entry in manifest.scenes)
            {
                var path = entry.creator ? Path.Combine(Root, SceneKit.SceneManifest.Folder,entry.id) : Path.Combine(Root, entry.id);
                if (!entry.external)
                {
                    if (File.Exists(path + ".hidden")) result.Add(entry.id, (SceneAvailability.Hidden, 0, 0, 0));
                    continue;
                }
                // The catalog ID is stable even when a direct copy kept its Chinese name.
                var final = new FileInfo(ScenePackCatalog.BundlePath(Root, entry.id, entry.title, entry.bundleFile));
                var part = new FileInfo(path + ".part");
                var state = SceneAvailability.Missing;
                long stamp = 0, length = 0;
                if (final.Exists)
                {
                    stamp = final.LastWriteTimeUtc.Ticks;
                    length = final.Length;
                    if (!hashes.TryGetValue(entry.id, out var cached) || cached.modified != stamp ||
                        cached.length != length || cached.name != final.Name)
                    {
                        bool valid = entry.creator
                            ? length == entry.bundleOffset + entry.bytes &&
                              SceneKit.ScenePackage.Digest(final.FullName, entry.bundleOffset) == entry.sha256
                            : length >= 8 && length <= SceneKit.SceneManifest.MaxBytes && ScenePackCatalog.HasUnityFSHeader(final.FullName);
                        hashes[entry.id] = cached = (stamp, length, final.Name, valid);
                    }
                    state = cached.valid ? SceneAvailability.Ready : SceneAvailability.Invalid;
                }
                else hashes.Remove(entry.id);
                int percent = 0;
                if (state != SceneAvailability.Ready && part.Exists &&
                    DateTime.UtcNow - part.LastWriteTimeUtc < TimeSpan.FromSeconds(45))
                {
                    state = SceneAvailability.Transferring;
                    percent = entry.bytes > 0 ? (int)Math.Min(99L, part.Length * 100L / entry.bytes) : 0;
                }
                result.Add(entry.id, (state, percent, stamp, length));
            }
            return result;
        }
    }
}
