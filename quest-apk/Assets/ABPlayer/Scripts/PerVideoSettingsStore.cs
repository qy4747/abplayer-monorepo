using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Bounded LRU JSON store for extensible per-video playback/display memory and
    /// folder/series skip-intro/outro preferences. Writes atomically via temp file in
    /// Application.persistentDataPath and never logs URLs, file paths, or secrets.
    /// </summary>
    public sealed class PerVideoSettingsStore
    {
        public const string DefaultFileName = "abplayer_per_video_settings.json";
        public const long MaxStoreFileBytes = PerVideoSettingsFileIo.MaxStoreFileBytes;
        const double SaveDebounceSeconds = 0.75;
        const double RetryAfterWriteFailureSeconds = 5.0;

        enum LoadHealth
        {
            Ok = 0,
            TransientIoError = 1
        }

        static PerVideoSettingsStore instance;

        readonly string filePath;
        readonly int maxVideoEntries;
        readonly int maxSeriesEntries;
        readonly bool useDefaultPreviewGate;
        PerVideoSettingsDocument doc = new PerVideoSettingsDocument();
        readonly List<PerVideoSettingsRules.PendingOperation> pendingOps = new List<PerVideoSettingsRules.PendingOperation>();
        LoadHealth loadHealth = LoadHealth.Ok;
        bool loaded;
        bool dirty;
        double flushAtRealtimeSec = -1.0;

        public bool IsWriteLockedByLoadError => loadHealth == LoadHealth.TransientIoError;

        public event Action<string> VideoSettingsChanged;
        public event Action<string> SeriesSkipChanged;
        public event Action TransientLoadRecovered;

        public static PerVideoSettingsStore Instance
        {
            get
            {
                if (instance == null)
                {
                    string dir = "";
                    try { dir = Application.persistentDataPath ?? ""; }
                    catch { dir = ""; }
                    string path = string.IsNullOrEmpty(dir) ? "" : Path.Combine(dir, DefaultFileName);
                    instance = new PerVideoSettingsStore(path, PerVideoSettingsRules.DefaultMaxVideoEntries,
                        PerVideoSettingsRules.DefaultMaxSeriesEntries, useDefaultPreviewGate: true);
                }
                return instance;
            }
        }

        public PerVideoSettingsStore(
            string storageFilePath,
            int maxVideoEntries = PerVideoSettingsRules.DefaultMaxVideoEntries,
            int maxSeriesEntries = PerVideoSettingsRules.DefaultMaxSeriesEntries,
            bool useDefaultPreviewGate = false)
        {
            filePath = storageFilePath ?? "";
            this.maxVideoEntries = maxVideoEntries < 1 ? 1 : maxVideoEntries;
            this.maxSeriesEntries = maxSeriesEntries < 1 ? 1 : maxSeriesEntries;
            this.useDefaultPreviewGate = useDefaultPreviewGate;
        }

        public int VideoCount
        {
            get
            {
                EnsureLoaded();
                return doc.Videos != null ? doc.Videos.Count : 0;
            }
        }

        public int SeriesSkipCount
        {
            get
            {
                EnsureLoaded();
                return doc.SeriesSkip != null ? doc.SeriesSkip.Count : 0;
            }
        }

        public bool TryGetVideo(string rawMediaKey, out PerVideoSettingsRecord record, bool touchLru = true)
        {
            EnsureLoaded();
            long nowMs = NowUnixMs();
            // Update in-memory LRU timestamp only; never mark dirty or write disk on read-only access.
            return PerVideoSettingsRules.TryGetVideo(doc, rawMediaKey, out record, nowMs, touchLru);
        }

        internal bool AdoptEmbyPage(string episodeKey, int page)
        {
            EnsureLoaded();
            if (IsWriteLockedByLoadError || !PerVideoSettingsRules.AdoptEmbyPage(doc, episodeKey, page)) return false;
            Debug.Log($"[ABPSettings] emby=legacy_page_restored page={page}");
            MarkDirty(false);
            return true;
        }

        public bool UpdateVideo(string rawMediaKey, Action<PerVideoSettingsRecord> mutator, bool flushImmediately = false)
        {
            EnsureLoaded();
            string normalizedKey = PerVideoSettingsRules.NormalizeMediaKey(rawMediaKey);
            if (normalizedKey.Length == 0 || mutator == null) return false;

            long nowMs = NowUnixMs();
            bool changed = PerVideoSettingsRules.UpsertVideo(doc, normalizedKey, mutator, nowMs, maxVideoEntries);
            if (loadHealth == LoadHealth.TransientIoError)
            {
                pendingOps.Add(PerVideoSettingsRules.PendingOperation.ForUpsertVideo(normalizedKey, mutator, nowMs));
                MarkDirty(flushImmediately);
                if (changed) VideoSettingsChanged?.Invoke(normalizedKey);
                return changed;
            }
            if (changed)
            {
                MarkDirty(flushImmediately);
                VideoSettingsChanged?.Invoke(normalizedKey);
            }
            return changed;
        }

        public bool RemoveVideo(string rawMediaKey, bool flushImmediately = false)
        {
            EnsureLoaded();
            string normalizedKey = PerVideoSettingsRules.NormalizeMediaKey(rawMediaKey);
            if (normalizedKey.Length == 0) return false;
            bool removed = PerVideoSettingsRules.RemoveVideo(doc, normalizedKey);
            if (loadHealth == LoadHealth.TransientIoError)
                pendingOps.Add(PerVideoSettingsRules.PendingOperation.ForRemoveVideo(normalizedKey));
            else if (!removed)
                return false;
            MarkDirty(flushImmediately);
            VideoSettingsChanged?.Invoke(normalizedKey);
            return true;
        }

        public bool TryGetSeriesSkip(string rawSeriesKey, out SkipIntroOutroConfig config, bool touchLru = true)
        {
            EnsureLoaded();
            return PerVideoSettingsRules.TryGetSeriesSkip(doc, rawSeriesKey, out config, NowUnixMs(), touchLru);
        }

        public bool SetSeriesSkip(string rawSeriesKey, int introSeconds, int outroSeconds, bool flushImmediately = false)
        {
            EnsureLoaded();
            string normalizedKey = PerVideoSettingsRules.NormalizeSeriesKey(rawSeriesKey);
            if (normalizedKey.Length == 0) return false;

            long nowMs = NowUnixMs();
            bool changed = PerVideoSettingsRules.UpsertSeriesSkip(doc, normalizedKey, introSeconds, outroSeconds, nowMs, maxSeriesEntries);
            if (loadHealth == LoadHealth.TransientIoError)
            {
                pendingOps.Add(PerVideoSettingsRules.PendingOperation.ForUpsertSeriesSkip(normalizedKey, introSeconds, outroSeconds, nowMs));
                MarkDirty(flushImmediately);
                if (changed) SeriesSkipChanged?.Invoke(normalizedKey);
                return changed;
            }
            if (changed)
            {
                MarkDirty(flushImmediately);
                SeriesSkipChanged?.Invoke(normalizedKey);
            }
            return changed;
        }

        public bool UpdateSeriesSkip(string rawSeriesKey, Func<SkipIntroOutroConfig, SkipIntroOutroConfig> mutator, bool flushImmediately = false)
        {
            EnsureLoaded();
            string normalizedKey = PerVideoSettingsRules.NormalizeSeriesKey(rawSeriesKey);
            if (normalizedKey.Length == 0 || mutator == null) return false;

            long nowMs = NowUnixMs();
            bool changed = PerVideoSettingsRules.UpdateSeriesSkip(doc, normalizedKey, mutator, nowMs, maxSeriesEntries);
            if (loadHealth == LoadHealth.TransientIoError)
            {
                pendingOps.Add(PerVideoSettingsRules.PendingOperation.ForUpdateSeriesSkip(normalizedKey, mutator, nowMs));
                MarkDirty(flushImmediately);
                if (changed) SeriesSkipChanged?.Invoke(normalizedKey);
                return changed;
            }
            if (changed)
            {
                MarkDirty(flushImmediately);
                SeriesSkipChanged?.Invoke(normalizedKey);
            }
            return changed;
        }

        public bool ClearSeriesSkip(string rawSeriesKey, bool flushImmediately = false)
        {
            EnsureLoaded();
            string normalizedKey = PerVideoSettingsRules.NormalizeSeriesKey(rawSeriesKey);
            if (normalizedKey.Length == 0) return false;
            bool removed = PerVideoSettingsRules.RemoveSeriesSkip(doc, normalizedKey);
            if (loadHealth == LoadHealth.TransientIoError)
                pendingOps.Add(PerVideoSettingsRules.PendingOperation.ForRemoveSeriesSkip(normalizedKey));
            else if (!removed)
                return false;
            MarkDirty(flushImmediately);
            SeriesSkipChanged?.Invoke(normalizedKey);
            return true;
        }

        public void Tick(double nowRealtimeSec)
        {
            if (flushAtRealtimeSec < 0.0 || nowRealtimeSec < flushAtRealtimeSec) return;
            if (dirty)
            {
                Flush();
            }
            else if (loadHealth == LoadHealth.TransientIoError)
            {
                if (TryRecoverTransientLoad())
                    flushAtRealtimeSec = -1.0;
            }
        }

        bool TryRecoverTransientLoad()
        {
            if (loadHealth != LoadHealth.TransientIoError) return true;
            if (!CanPersistToDisk())
            {
                pendingOps.Clear();
                loadHealth = LoadHealth.Ok;
                return true;
            }
            var reloadStatus = PerVideoSettingsFileIo.LoadWithRecovery(
                filePath,
                out var diskDoc,
                out string reloadErr,
                maxVideoEntries,
                maxSeriesEntries);
            if (reloadStatus == PerVideoStoreLoadStatus.TransientIoError)
            {
                ScheduleFlushRetry();
                return false;
            }
            if (reloadStatus == PerVideoStoreLoadStatus.RecoveredFromBackup)
                Debug.LogWarning("[PerVideoSettingsStore] recovered settings from backup after transient error cleared: " + reloadErr);
            else if (reloadStatus == PerVideoStoreLoadStatus.CorruptResetEmpty)
                Debug.LogWarning("[PerVideoSettingsStore] primary store quarantined after transient error cleared: " + reloadErr);

            doc = PerVideoSettingsRules.ReplayPendingOperations(
                diskDoc, pendingOps, maxVideoEntries, maxSeriesEntries);
            pendingOps.Clear();
            loadHealth = LoadHealth.Ok;
            TransientLoadRecovered?.Invoke();
            return true;
        }

        public bool Flush()
        {
            if (!dirty) return true;
            if (!CanPersistToDisk())
            {
                dirty = false;
                flushAtRealtimeSec = -1.0;
                return true;
            }
            if (loadHealth == LoadHealth.TransientIoError && !TryRecoverTransientLoad())
            {
                return false;
            }

            string payload = PerVideoSettingsRules.SerializeJson(doc, maxVideoEntries, maxSeriesEntries);
            if (!PerVideoSettingsFileIo.WriteAtomicWithBackup(filePath, payload, out string errType))
            {
                if (!string.IsNullOrEmpty(errType))
                    Debug.LogWarning("[PerVideoSettingsStore] save failed: " + errType);
                ScheduleFlushRetry();
                return false;
            }

            Debug.Log("[ABPSettings] save=ok");
            dirty = false;
            flushAtRealtimeSec = -1.0;
            return true;
        }

        public void Reload()
        {
            loaded = false;
            loadHealth = LoadHealth.Ok;
            pendingOps.Clear();
            dirty = false;
            flushAtRealtimeSec = -1.0;
            EnsureLoaded();
        }

        void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            loadHealth = LoadHealth.Ok;
            doc = new PerVideoSettingsDocument();

            if (!CanPersistToDisk()) return;

            var status = PerVideoSettingsFileIo.LoadWithRecovery(
                filePath,
                out var loadedDoc,
                out string errType,
                maxVideoEntries,
                maxSeriesEntries);

            if (status == PerVideoStoreLoadStatus.TransientIoError)
            {
                loadHealth = LoadHealth.TransientIoError;
                doc = new PerVideoSettingsDocument();
                ScheduleFlushRetry();
                Debug.LogWarning("[PerVideoSettingsStore] transient load error (write-locked): " + errType);
                return;
            }

            if (status == PerVideoStoreLoadStatus.RecoveredFromBackup)
                Debug.LogWarning("[PerVideoSettingsStore] recovered settings from backup after primary issue: " + errType);
            else if (status == PerVideoStoreLoadStatus.CorruptResetEmpty)
                Debug.LogWarning("[PerVideoSettingsStore] primary store quarantined as corrupt; initialized empty: " + errType);

            doc = loadedDoc ?? new PerVideoSettingsDocument();
        }

        void ScheduleFlushRetry()
        {
            double now = 0.0;
            try { now = Time.realtimeSinceStartupAsDouble; }
            catch { now = 0.0; }
            flushAtRealtimeSec = now + RetryAfterWriteFailureSeconds;
        }

        void MarkDirty(bool flushImmediately)
        {
            dirty = true;
            if (flushImmediately)
            {
                Flush();
                return;
            }
            double now = 0.0;
            try { now = Time.realtimeSinceStartupAsDouble; }
            catch { now = 0.0; }
            flushAtRealtimeSec = now + SaveDebounceSeconds;
        }

        bool CanPersistToDisk()
        {
            if (string.IsNullOrEmpty(filePath)) return false;
            if (useDefaultPreviewGate)
            {
                try
                {
                    if (PlayerApp.GetNetworkManager()?.Connections.IsPreview == true)
                        return false;
                }
                catch { }
            }
            return true;
        }

        static long NowUnixMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
