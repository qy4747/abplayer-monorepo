using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ABPlayer
{
    /// <summary>
    /// Bounded LRU local cache for offline ASR timestamped subtitle tracks keyed by
    /// <see cref="OfflineAsrRules.BuildMediaCacheKey"/> (reusing Phase 1's privacy-safe
    /// <see cref="PerVideoSettingsRules.NormalizeMediaKey"/>).
    /// Enables zero-inference-latency replay on second watch and safe one-click cleanup.
    /// Pure .NET Standard 2.1 (C# 9.0) so PlaybackRules.Tests exercises real disk persistence.
    /// </summary>
    public sealed class OfflineAsrCacheStore
    {
        const string FileExtension = ".asr.json";
        const string TempSuffix = ".tmp";

        readonly string cacheDirectory;
        readonly long maxCacheBytes;
        readonly int maxCacheEntries;
        readonly object gate = new object();

        public string CacheDirectory => cacheDirectory;

        public OfflineAsrCacheStore(
            string cacheDirectory,
            long maxCacheBytes = OfflineAsrRules.MaxSubtitleCacheBytes,
            int maxCacheEntries = OfflineAsrRules.MaxSubtitleCacheEntries)
        {
            this.cacheDirectory = cacheDirectory ?? "";
            this.maxCacheBytes = maxCacheBytes < 4096L ? 4096L : maxCacheBytes;
            this.maxCacheEntries = maxCacheEntries < 1 ? 1 : maxCacheEntries;
        }

        public bool Exists(string cacheKey)
        {
            string path = ResolveSafeCacheFilePath(cacheKey);
            if (string.IsNullOrEmpty(path)) return false;
            lock (gate)
            {
                return File.Exists(path);
            }
        }

        public bool TryLoad(string cacheKey, out OfflineAsrCacheDocument document)
        {
            return TryLoadValidated(cacheKey, expectedNormalizedMediaKey: "", expectedModelId: "", out document);
        }

        public bool TryLoadValidated(
            string cacheKey,
            string expectedNormalizedMediaKey,
            string expectedModelId,
            out OfflineAsrCacheDocument document)
        {
            document = null;
            string path = ResolveSafeCacheFilePath(cacheKey);
            if (string.IsNullOrEmpty(path)) return false;

            lock (gate)
            {
                if (!File.Exists(path)) return false;
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Length <= 0L || fi.Length > DualSubtitleRules.MaxSubtitleBytes * 2L)
                        return false;
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    if (!OfflineAsrRules.TryDeserializeCacheJson(json, out document) ||
                        !OfflineAsrRules.ValidateCacheDocument(document, cacheKey.Trim(), expectedNormalizedMediaKey, expectedModelId))
                    {
                        document = null;
                        TryDeleteCorruptFile(path);
                        return false;
                    }
                    try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        public bool Save(OfflineAsrCacheDocument document)
        {
            if (document == null || string.IsNullOrWhiteSpace(document.CacheKey)) return false;
            string path = ResolveSafeCacheFilePath(document.CacheKey);
            if (string.IsNullOrEmpty(path)) return false;

            document.UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string payload = OfflineAsrRules.SerializeCacheJson(document);

            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(cacheDirectory);
                    string tmpPath = path + TempSuffix;
                    File.WriteAllText(tmpPath, payload, Encoding.UTF8);
                    if (File.Exists(path))
                    {
                        try { File.Replace(tmpPath, path, null); }
                        catch
                        {
                            File.Delete(path);
                            File.Move(tmpPath, path);
                        }
                    }
                    else
                    {
                        File.Move(tmpPath, path);
                    }
                    EnforceBudgetLocked(document.CacheKey);
                    return true;
                }
                catch
                {
                    try
                    {
                        string tmpPath = path + TempSuffix;
                        if (File.Exists(tmpPath)) File.Delete(tmpPath);
                    }
                    catch { }
                    return false;
                }
            }
        }

        public bool Remove(string cacheKey)
        {
            string path = ResolveSafeCacheFilePath(cacheKey);
            if (string.IsNullOrEmpty(path)) return false;
            lock (gate)
            {
                if (!File.Exists(path)) return false;
                try
                {
                    File.Delete(path);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        public long GetTotalDiskBytes(out int entryCount)
        {
            entryCount = 0;
            if (string.IsNullOrEmpty(cacheDirectory)) return 0L;
            lock (gate)
            {
                if (!Directory.Exists(cacheDirectory)) return 0L;
                long total = 0L;
                try
                {
                    foreach (string file in Directory.EnumerateFiles(cacheDirectory, "*" + FileExtension, SearchOption.TopDirectoryOnly))
                    {
                        total += new FileInfo(file).Length;
                        entryCount++;
                    }
                }
                catch { }
                return total;
            }
        }

        public long ClearAll()
        {
            if (string.IsNullOrEmpty(cacheDirectory)) return 0L;
            lock (gate)
            {
                if (!Directory.Exists(cacheDirectory)) return 0L;
                long freed = 0L;
                try
                {
                    foreach (string file in Directory.EnumerateFiles(cacheDirectory, "*", SearchOption.TopDirectoryOnly))
                    {
                        if (!file.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase) &&
                            !file.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        long len = new FileInfo(file).Length;
                        try
                        {
                            File.Delete(file);
                            freed += len;
                        }
                        catch { }
                    }
                }
                catch { }
                return freed;
            }
        }

        void EnforceBudgetLocked(string protectedCacheKey)
        {
            if (!Directory.Exists(cacheDirectory)) return;
            var entries = new List<OfflineAsrCacheEntryMeta>();
            try
            {
                foreach (string file in Directory.EnumerateFiles(cacheDirectory, "*" + FileExtension, SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    if (string.IsNullOrEmpty(name) || name.Length <= FileExtension.Length) continue;
                    string key = name.Substring(0, name.Length - FileExtension.Length);
                    var fi = new FileInfo(file);
                    long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    entries.Add(new OfflineAsrCacheEntryMeta(key, fi.Length, mtime));
                }
            }
            catch
            {
                return;
            }

            var evictions = OfflineAsrRules.SelectCacheEvictions(entries, maxCacheBytes, maxCacheEntries, protectedCacheKey);
            for (int i = 0; i < evictions.Count; i++)
            {
                string target = ResolveSafeCacheFilePath(evictions[i]);
                if (!string.IsNullOrEmpty(target) && File.Exists(target))
                {
                    try { File.Delete(target); } catch { }
                }
            }
        }

        string ResolveSafeCacheFilePath(string cacheKey)
        {
            if (string.IsNullOrEmpty(cacheDirectory) || string.IsNullOrWhiteSpace(cacheKey)) return "";
            string trimmed = cacheKey.Trim();
            if (!OfflineAsrRules.IsSafeRelativePath(trimmed) || trimmed.IndexOf('/') >= 0) return "";
            string fullRoot = Path.GetFullPath(cacheDirectory);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                fullRoot += Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(Path.Combine(cacheDirectory, trimmed + FileExtension));
            return fullPath.StartsWith(fullRoot, StringComparison.Ordinal) ? fullPath : "";
        }

        static void TryDeleteCorruptFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
