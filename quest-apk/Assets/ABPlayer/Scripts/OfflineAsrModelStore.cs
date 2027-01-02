using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ABPlayer
{
    /// <summary>
    /// Live status snapshot for a single on-demand offline ASR model pack.
    /// </summary>
    public sealed class OfflineAsrModelStatusSnapshot
    {
        public string ModelId = "";
        public string DisplayName = "";
        public OfflineAsrEngineKind EngineKind;
        public string SupportedLanguages = "";
        public string Summary = "";
        public OfflineAsrModelInstallState State = OfflineAsrModelInstallState.NotInstalled;
        public long DownloadedBytes;
        public long TotalBytes;
        public long DiskBytes;
        public long PartialBytes;
        public float Progress01;
        public string StatusText = "";
        public string ErrorMessage = "";
        public string InstalledDirectory = "";
        public bool Sha256Verified;
    }

    /// <summary>
    /// Disk usage summary across all on-demand ASR model directories and partial downloads.
    /// </summary>
    public readonly struct OfflineAsrDiskUsage
    {
        public readonly long InstalledModelBytes;
        public readonly long PartialDownloadBytes;
        public readonly long TotalModelStoreBytes;
        public readonly int InstalledModelCount;

        public OfflineAsrDiskUsage(long installedModelBytes, long partialDownloadBytes, int installedModelCount)
        {
            InstalledModelBytes = installedModelBytes < 0L ? 0L : installedModelBytes;
            PartialDownloadBytes = partialDownloadBytes < 0L ? 0L : partialDownloadBytes;
            TotalModelStoreBytes = InstalledModelBytes + PartialDownloadBytes;
            InstalledModelCount = installedModelCount < 0 ? 0 : installedModelCount;
        }
    }

    /// <summary>
    /// On-demand offline ASR model store (SenseVoice / Moonshine) stored strictly outside the APK
    /// under app-private persistent storage. Supports:
    /// - HTTP Range resumable downloads with primary + mirror fallback
    /// - Instant cancellation without leaking background threads or corrupting partial files
    /// - Streaming SHA-256 verification before atomic file promotion
    /// - Per-model and total disk usage reporting + one-click cleanup
    /// Pure .NET Standard 2.1 (C# 9.0) so both Unity runtime and PlaybackRules.Tests exercise the exact store.
    /// </summary>
    public sealed class OfflineAsrModelStore
    {
        const string VerifiedMarkerName = ".verified.sha256";
        const string PartSuffix = ".part";
        const int StreamBufferSize = 64 * 1024;
        const int HttpTimeoutMs = 20000;

        sealed class ActiveDownload
        {
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public HttpWebRequest CurrentRequest;
            public Task Worker;
            public volatile bool CancelRequested;
        }

        sealed class RuntimeModelState
        {
            public OfflineAsrModelInstallState State = OfflineAsrModelInstallState.NotInstalled;
            public long DownloadedBytes;
            public long TotalBytes;
            public string StatusText = "";
            public string ErrorMessage = "";
            public bool Sha256Verified;
        }

        readonly string rootDirectory;
        readonly List<OfflineAsrModelManifest> catalog;
        readonly object gate = new object();
        readonly Dictionary<string, RuntimeModelState> states = new Dictionary<string, RuntimeModelState>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, ActiveDownload> activeDownloads = new Dictionary<string, ActiveDownload>(StringComparer.OrdinalIgnoreCase);

        public event Action StateChanged;

        public string RootDirectory => rootDirectory;

        public OfflineAsrModelStore(string modelsRootDirectory, IReadOnlyList<OfflineAsrModelManifest> customCatalog = null)
        {
            rootDirectory = modelsRootDirectory ?? "";
            catalog = new List<OfflineAsrModelManifest>();
            IReadOnlyList<OfflineAsrModelManifest> src = customCatalog ?? OfflineAsrRules.GetBuiltInModels();
            if (src != null)
            {
                for (int i = 0; i < src.Count; i++)
                {
                    if (src[i] != null && OfflineAsrRules.ValidateManifest(src[i], out _))
                    {
                        catalog.Add(src[i]);
                        states[src[i].ModelId] = new RuntimeModelState
                        {
                            TotalBytes = src[i].TotalExpectedBytes
                        };
                    }
                }
            }
            RefreshInstalledStatesFromDisk();
        }

        public IReadOnlyList<OfflineAsrModelManifest> Catalog => catalog;

        public OfflineAsrModelManifest FindManifest(string modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return null;
            string trimmed = modelId.Trim();
            for (int i = 0; i < catalog.Count; i++)
            {
                if (string.Equals(catalog[i].ModelId, trimmed, StringComparison.OrdinalIgnoreCase))
                    return catalog[i];
            }
            return null;
        }

        public string GetModelDirectory(string modelId)
        {
            if (string.IsNullOrEmpty(rootDirectory) || string.IsNullOrWhiteSpace(modelId)) return "";
            if (!OfflineAsrRules.IsSafeRelativePath(modelId.Trim())) return "";
            return Path.Combine(rootDirectory, modelId.Trim());
        }

        public bool IsModelInstalled(string modelId)
        {
            var manifest = FindManifest(modelId);
            if (manifest == null) return false;
            return CheckModelFilesPresentAndMarked(manifest, verifyHashes: false);
        }

        public bool VerifyInstalledModelIntegrity(string modelId, out string error)
        {
            error = "";
            var manifest = FindManifest(modelId);
            if (manifest == null)
            {
                error = "未知模型：" + (modelId ?? "");
                return false;
            }
            bool ok = CheckModelFilesPresentAndMarked(manifest, verifyHashes: true);
            if (!ok)
            {
                // Revoke verified marker immediately on corruption so IsModelInstalled() and StartDownload() never trust corrupt files (P1-14).
                string dir = GetModelDirectory(manifest.ModelId);
                if (!string.IsNullOrEmpty(dir))
                    TryDeleteFileWithinRoot(Path.Combine(dir, VerifiedMarkerName));
            }
            lock (gate)
            {
                if (states.TryGetValue(manifest.ModelId, out var st) && !activeDownloads.ContainsKey(manifest.ModelId))
                {
                    st.Sha256Verified = ok;
                    st.State = ok ? OfflineAsrModelInstallState.Installed : OfflineAsrModelInstallState.Error;
                    st.StatusText = ok ? "SHA256 校验通过" : "文件不完整或校验失败";
                    st.ErrorMessage = ok ? "" : "模型文件损坏，请重新下载";
                }
            }
            if (!ok) error = "模型 SHA256 校验失败";
            RaiseStateChanged();
            return ok;
        }

        public void RefreshInstalledStatesFromDisk()
        {
            lock (gate)
            {
                for (int i = 0; i < catalog.Count; i++)
                {
                    var manifest = catalog[i];
                    if (activeDownloads.ContainsKey(manifest.ModelId)) continue;
                    if (!states.TryGetValue(manifest.ModelId, out var st))
                    {
                        st = new RuntimeModelState();
                        states[manifest.ModelId] = st;
                    }
                    st.TotalBytes = manifest.TotalExpectedBytes;
                    if (CheckModelFilesPresentAndMarked(manifest, verifyHashes: false))
                    {
                        st.State = OfflineAsrModelInstallState.Installed;
                        st.DownloadedBytes = manifest.TotalExpectedBytes;
                        st.Sha256Verified = true;
                        st.StatusText = "已安装（SHA256 已校验）";
                        st.ErrorMessage = "";
                    }
                    else
                    {
                        long partial = ComputeModelDiskBytes(manifest.ModelId, out long installedFileBytes);
                        st.State = OfflineAsrModelInstallState.NotInstalled;
                        st.DownloadedBytes = Math.Min(manifest.TotalExpectedBytes, installedFileBytes + partial);
                        st.Sha256Verified = false;
                        st.StatusText = partial > 0L ? "已暂停（可断点续传）" : "未下载";
                        st.ErrorMessage = "";
                    }
                }
            }
        }

        public OfflineAsrModelStatusSnapshot GetStatus(string modelId)
        {
            var manifest = FindManifest(modelId);
            if (manifest == null) return null;

            long partialBytes = ComputeModelDiskBytes(manifest.ModelId, out long finalBytes);
            lock (gate)
            {
                states.TryGetValue(manifest.ModelId, out var st);
                long total = manifest.TotalExpectedBytes;
                long dl = st != null ? st.DownloadedBytes : finalBytes + partialBytes;
                if (st != null && st.State == OfflineAsrModelInstallState.Installed)
                    dl = total;

                return new OfflineAsrModelStatusSnapshot
                {
                    ModelId = manifest.ModelId,
                    DisplayName = manifest.DisplayName,
                    EngineKind = manifest.EngineKind,
                    SupportedLanguages = manifest.SupportedLanguages,
                    Summary = manifest.Summary,
                    State = st != null ? st.State : OfflineAsrModelInstallState.NotInstalled,
                    DownloadedBytes = dl,
                    TotalBytes = total,
                    DiskBytes = finalBytes + partialBytes,
                    PartialBytes = partialBytes,
                    Progress01 = OfflineAsrRules.ComputeAggregateProgress01(dl, total),
                    StatusText = st != null ? st.StatusText : "",
                    ErrorMessage = st != null ? st.ErrorMessage : "",
                    InstalledDirectory = st != null && st.State == OfflineAsrModelInstallState.Installed
                        ? GetModelDirectory(manifest.ModelId)
                        : "",
                    Sha256Verified = st != null && st.Sha256Verified
                };
            }
        }

        public List<OfflineAsrModelStatusSnapshot> GetAllStatuses()
        {
            var list = new List<OfflineAsrModelStatusSnapshot>(catalog.Count);
            for (int i = 0; i < catalog.Count; i++)
            {
                var snap = GetStatus(catalog[i].ModelId);
                if (snap != null) list.Add(snap);
            }
            return list;
        }

        public OfflineAsrDiskUsage GetDiskUsage()
        {
            long installedBytes = 0L;
            long partialBytes = 0L;
            int installedCount = 0;
            for (int i = 0; i < catalog.Count; i++)
            {
                var m = catalog[i];
                long part = ComputeModelDiskBytes(m.ModelId, out long finalBytes);
                installedBytes += finalBytes;
                partialBytes += part;
                if (CheckModelFilesPresentAndMarked(m, verifyHashes: false))
                    installedCount++;
            }
            return new OfflineAsrDiskUsage(installedBytes, partialBytes, installedCount);
        }

        public bool StartDownload(string modelId)
        {
            var manifest = FindManifest(modelId);
            if (manifest == null || string.IsNullOrEmpty(rootDirectory)) return false;

            ActiveDownload dl;
            lock (gate)
            {
                if (activeDownloads.ContainsKey(manifest.ModelId)) return false;
                if (CheckModelFilesPresentAndMarked(manifest, verifyHashes: false))
                {
                    if (states.TryGetValue(manifest.ModelId, out var installed))
                    {
                        installed.State = OfflineAsrModelInstallState.Installed;
                        installed.DownloadedBytes = manifest.TotalExpectedBytes;
                        installed.Sha256Verified = true;
                        installed.StatusText = "已安装（SHA256 已校验）";
                        installed.ErrorMessage = "";
                    }
                    RaiseStateChanged();
                    return true;
                }

                dl = new ActiveDownload();
                activeDownloads[manifest.ModelId] = dl;
                if (!states.TryGetValue(manifest.ModelId, out var st))
                {
                    st = new RuntimeModelState();
                    states[manifest.ModelId] = st;
                }
                st.State = OfflineAsrModelInstallState.Downloading;
                st.TotalBytes = manifest.TotalExpectedBytes;
                st.ErrorMessage = "";
                st.StatusText = "正在连接模型源…";
                st.Sha256Verified = false;
            }

            RaiseStateChanged();
            dl.Worker = Task.Run(() => DownloadWorker(manifest, dl));
            return true;
        }

        public bool CancelDownload(string modelId)
        {
            var manifest = FindManifest(modelId);
            if (manifest == null) return false;

            ActiveDownload dl;
            lock (gate)
            {
                if (!activeDownloads.TryGetValue(manifest.ModelId, out dl)) return false;
                dl.CancelRequested = true;
                if (states.TryGetValue(manifest.ModelId, out var st))
                {
                    st.State = OfflineAsrModelInstallState.Cancelling;
                    st.StatusText = "正在取消下载…";
                }
            }

            try { dl.Cts.Cancel(); } catch { }
            try { dl.CurrentRequest?.Abort(); } catch { }
            RaiseStateChanged();
            return true;
        }

        public void CancelAllDownloads()
        {
            List<string> ids;
            lock (gate)
            {
                ids = new List<string>(activeDownloads.Keys);
            }
            for (int i = 0; i < ids.Count; i++)
                CancelDownload(ids[i]);
        }

        public async Task WaitForDownloadAsync(string modelId, int timeoutMs = 10000)
        {
            ActiveDownload dl = null;
            lock (gate)
            {
                if (!string.IsNullOrEmpty(modelId))
                    activeDownloads.TryGetValue(modelId.Trim(), out dl);
            }
            if (dl?.Worker == null) return;
            await Task.WhenAny(dl.Worker, Task.Delay(Math.Max(50, timeoutMs))).ConfigureAwait(false);
        }

        public bool DeleteModel(string modelId)
        {
            var manifest = FindManifest(modelId);
            if (manifest == null || string.IsNullOrEmpty(rootDirectory)) return false;

            ActiveDownload running = null;
            lock (gate)
            {
                activeDownloads.TryGetValue(manifest.ModelId, out running);
            }
            if (running != null)
            {
                CancelDownload(manifest.ModelId);
                try { running.Worker?.Wait(3000); } catch { }
            }

            string dir = GetModelDirectory(manifest.ModelId);
            bool deleted = DeleteDirectoryWithinRoot(dir);
            bool stillExists = !string.IsNullOrEmpty(dir) && Directory.Exists(dir);
            if (!stillExists)
            {
                lock (gate)
                {
                    if (states.TryGetValue(manifest.ModelId, out var st))
                    {
                        st.State = OfflineAsrModelInstallState.NotInstalled;
                        st.DownloadedBytes = 0L;
                        st.Sha256Verified = false;
                        st.StatusText = "已清理";
                        st.ErrorMessage = "";
                    }
                }
            }
            else
            {
                RefreshInstalledStatesFromDisk();
            }
            RaiseStateChanged();
            return deleted && !stillExists;
        }

        public long ClearAllModels()
        {
            long beforeBytes = GetDiskUsage().TotalModelStoreBytes;
            CancelAllDownloads();
            for (int i = 0; i < catalog.Count; i++)
                DeleteModel(catalog[i].ModelId);
            long afterBytes = GetDiskUsage().TotalModelStoreBytes;
            return Math.Max(0L, beforeBytes - afterBytes);
        }

        // ==================== Background Download & Verification Worker ====================

        void DownloadWorker(OfflineAsrModelManifest manifest, ActiveDownload dl)
        {
            string modelDir = GetModelDirectory(manifest.ModelId);
            try
            {
                Directory.CreateDirectory(modelDir);
                string markerPath = Path.Combine(modelDir, VerifiedMarkerName);
                TryDeleteFileWithinRoot(markerPath);

                long completedBeforeCurrent = 0L;
                for (int i = 0; i < manifest.Files.Count; i++)
                {
                    dl.Cts.Token.ThrowIfCancellationRequested();
                    var spec = manifest.Files[i];
                    string finalPath = ResolveSafeChildPath(modelDir, spec.RelativePath);
                    string partPath = finalPath + PartSuffix;

                    if (File.Exists(finalPath) && new FileInfo(finalPath).Length == spec.ExpectedBytes)
                    {
                        UpdateProgress(manifest.ModelId, OfflineAsrModelInstallState.Verifying,
                            completedBeforeCurrent + spec.ExpectedBytes,
                            "校验已有文件 (" + (i + 1) + "/" + manifest.Files.Count + ")…");
                        if (VerifyFileSha256(finalPath, spec.Sha256Hex))
                        {
                            TryDeleteFileWithinRoot(partPath);
                            completedBeforeCurrent += spec.ExpectedBytes;
                            continue;
                        }
                        TryDeleteFileWithinRoot(finalPath);
                    }

                    string fileParent = Path.GetDirectoryName(finalPath);
                    if (!string.IsNullOrEmpty(fileParent))
                        Directory.CreateDirectory(fileParent);

                    DownloadSingleFileWithFallback(manifest.ModelId, spec, partPath, i + 1, manifest.Files.Count, completedBeforeCurrent, dl);
                    dl.Cts.Token.ThrowIfCancellationRequested();

                    UpdateProgress(manifest.ModelId, OfflineAsrModelInstallState.Verifying,
                        completedBeforeCurrent + spec.ExpectedBytes,
                        "正在校验 SHA256 (" + (i + 1) + "/" + manifest.Files.Count + ")…");

                    if (!VerifyFileSha256(partPath, spec.Sha256Hex))
                    {
                        TryDeleteFileWithinRoot(partPath);
                        throw new InvalidDataException("SHA256 校验失败：" + spec.RelativePath);
                    }

                    // Re-check cancellation right before atomic promote so cancel during final SHA256 never installs (P2-08).
                    dl.Cts.Token.ThrowIfCancellationRequested();
                    PromoteAtomic(partPath, finalPath);
                    completedBeforeCurrent += spec.ExpectedBytes;
                }

                dl.Cts.Token.ThrowIfCancellationRequested();
                WriteVerifiedMarker(markerPath, manifest);

                lock (gate)
                {
                    if (states.TryGetValue(manifest.ModelId, out var st))
                    {
                        st.State = OfflineAsrModelInstallState.Installed;
                        st.DownloadedBytes = manifest.TotalExpectedBytes;
                        st.Sha256Verified = true;
                        st.StatusText = "已安装（SHA256 已校验）";
                        st.ErrorMessage = "";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                MarkCancelledState(manifest);
            }
            catch (Exception ex)
            {
                if (dl.CancelRequested || dl.Cts.IsCancellationRequested)
                {
                    MarkCancelledState(manifest);
                }
                else
                {
                    lock (gate)
                    {
                        if (states.TryGetValue(manifest.ModelId, out var st))
                        {
                            st.State = OfflineAsrModelInstallState.Error;
                            st.Sha256Verified = false;
                            st.ErrorMessage = ex.Message ?? "下载失败";
                            st.StatusText = "下载失败（可断点重试）";
                        }
                    }
                }
            }
            finally
            {
                dl.CurrentRequest = null;
                lock (gate)
                {
                    if (activeDownloads.TryGetValue(manifest.ModelId, out var current) && ReferenceEquals(current, dl))
                        activeDownloads.Remove(manifest.ModelId);
                }
                try { dl.Cts.Dispose(); } catch { }
                RaiseStateChanged();
            }
        }

        void MarkCancelledState(OfflineAsrModelManifest manifest)
        {
            long part = ComputeModelDiskBytes(manifest.ModelId, out long finalBytes);
            lock (gate)
            {
                if (states.TryGetValue(manifest.ModelId, out var st))
                {
                    st.State = OfflineAsrModelInstallState.NotInstalled;
                    st.DownloadedBytes = Math.Min(manifest.TotalExpectedBytes, finalBytes + part);
                    st.Sha256Verified = false;
                    st.ErrorMessage = "";
                    st.StatusText = part > 0L ? "已取消（已保留断点）" : "已取消";
                }
            }
        }

        void DownloadSingleFileWithFallback(
            string modelId,
            OfflineAsrModelFileSpec spec,
            string partPath,
            int fileOrdinal,
            int totalFiles,
            long completedBeforeCurrent,
            ActiveDownload dl)
        {
            Exception primaryErr = null;
            string[] candidates = !string.IsNullOrWhiteSpace(spec.MirrorUrl)
                ? new[] { spec.DownloadUrl, spec.MirrorUrl }
                : new[] { spec.DownloadUrl };

            for (int u = 0; u < candidates.Length; u++)
            {
                dl.Cts.Token.ThrowIfCancellationRequested();
                try
                {
                    DownloadFileFromUrl(modelId, spec, candidates[u], partPath, fileOrdinal, totalFiles, completedBeforeCurrent, dl, allowRangeReset: true);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (dl.CancelRequested || dl.Cts.IsCancellationRequested)
                        throw new OperationCanceledException(dl.Cts.Token);
                    primaryErr = ex;
                }
            }
            throw primaryErr ?? new IOException("模型文件下载失败：" + spec.RelativePath);
        }

        void DownloadFileFromUrl(
            string modelId,
            OfflineAsrModelFileSpec spec,
            string url,
            string partPath,
            int fileOrdinal,
            int totalFiles,
            long completedBeforeCurrent,
            ActiveDownload dl,
            bool allowRangeReset)
        {
            long existingBytes = 0L;
            if (File.Exists(partPath))
            {
                existingBytes = new FileInfo(partPath).Length;
                if (existingBytes > spec.ExpectedBytes)
                {
                    TryDeleteFileWithinRoot(partPath);
                    existingBytes = 0L;
                }
                else if (existingBytes == spec.ExpectedBytes)
                {
                    return;
                }
            }

            bool requestedRange = existingBytes > 0L;
#pragma warning disable SYSLIB0014 // HttpWebRequest is universally present in Unity .NET Standard 2.1
            var req = (HttpWebRequest)WebRequest.Create(url);
#pragma warning restore SYSLIB0014
            req.Method = "GET";
            req.Timeout = HttpTimeoutMs;
            req.ReadWriteTimeout = HttpTimeoutMs;
            req.AllowAutoRedirect = true;
            req.UserAgent = "ABPlayer-PICO-OfflineASR/1.0";
            if (requestedRange)
                req.AddRange(existingBytes);

            dl.CurrentRequest = req;
            HttpWebResponse resp = null;
            try
            {
                using (dl.Cts.Token.Register(() => { try { req.Abort(); } catch { } }))
                {
                    try
                    {
                        resp = (HttpWebResponse)req.GetResponse();
                    }
                    catch (WebException wex) when (wex.Response is HttpWebResponse errResp)
                    {
                        int errCode = (int)errResp.StatusCode;
                        errResp.Dispose();
                        var errAction = OfflineAsrRules.ComputeResumeAction(existingBytes, spec.ExpectedBytes, errCode, requestedRange);
                        if (allowRangeReset && errAction == OfflineAsrResumeAction.ResetCorruptPart)
                        {
                            TryDeleteFileWithinRoot(partPath);
                            // Retry once from byte 0 after deleting corrupt/out-of-range partial file.
                            DownloadFileFromUrl(modelId, spec, url, partPath, fileOrdinal, totalFiles, completedBeforeCurrent, dl, allowRangeReset: false);
                            return;
                        }
                        throw new IOException("HTTP " + errCode.ToString(CultureInfo.InvariantCulture));
                    }

                    int code = (int)resp.StatusCode;
                    if (code != 200 && code != 206)
                        throw new IOException("HTTP " + code.ToString(CultureInfo.InvariantCulture));

                    var action = OfflineAsrRules.ComputeResumeAction(existingBytes, spec.ExpectedBytes, code, requestedRange);
                    if (action == OfflineAsrResumeAction.AppendFromOffset)
                    {
                        // Verify server honored the exact requested byte offset via Content-Range (P2-09).
                        string contentRange = resp.Headers["Content-Range"];
                        if (!OfflineAsrRules.TryParseContentRangeStart(contentRange, out long actualStart) || actualStart != existingBytes)
                        {
                            resp.Dispose();
                            resp = null;
                            TryDeleteFileWithinRoot(partPath);
                            if (allowRangeReset)
                            {
                                DownloadFileFromUrl(modelId, spec, url, partPath, fileOrdinal, totalFiles, completedBeforeCurrent, dl, allowRangeReset: false);
                                return;
                            }
                            throw new IOException("断点续传 Content-Range 起点不匹配");
                        }
                    }
                    FileMode fileMode;
                    long fileOffset;
                    if (action == OfflineAsrResumeAction.AppendFromOffset)
                    {
                        fileMode = FileMode.Append;
                        fileOffset = existingBytes;
                    }
                    else
                    {
                        if (action == OfflineAsrResumeAction.ResetCorruptPart)
                            TryDeleteFileWithinRoot(partPath);
                        fileMode = FileMode.Create;
                        fileOffset = 0L;
                    }

                    byte[] buffer = new byte[StreamBufferSize];
                    long lastUiNotifyAtMs = 0L;
                    using var stream = resp.GetResponseStream();
                    if (stream == null) throw new IOException("空响应流");

                    using var fs = new FileStream(partPath, fileMode, FileAccess.Write, FileShare.None, StreamBufferSize);
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        dl.Cts.Token.ThrowIfCancellationRequested();
                        fs.Write(buffer, 0, read);
                        fileOffset += read;
                        if (fileOffset > spec.ExpectedBytes)
                        {
                            fs.Close();
                            TryDeleteFileWithinRoot(partPath);
                            throw new InvalidDataException("文件大小超出预期：" + spec.RelativePath);
                        }

                        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (nowMs - lastUiNotifyAtMs >= 160L)
                        {
                            lastUiNotifyAtMs = nowMs;
                            UpdateProgress(modelId, OfflineAsrModelInstallState.Downloading,
                                completedBeforeCurrent + fileOffset,
                                "下载中 (" + fileOrdinal + "/" + totalFiles + ") "
                                + OfflineAsrRules.FormatByteSize(completedBeforeCurrent + fileOffset));
                        }
                    }
                    fs.Flush();
                    if (fileOffset != spec.ExpectedBytes)
                        throw new IOException("下载未完成 (" + fileOffset + "/" + spec.ExpectedBytes + ")");
                }
            }
            finally
            {
                resp?.Dispose();
                if (ReferenceEquals(dl.CurrentRequest, req))
                    dl.CurrentRequest = null;
            }
        }

        void UpdateProgress(string modelId, OfflineAsrModelInstallState state, long downloadedBytes, string statusText)
        {
            lock (gate)
            {
                if (states.TryGetValue(modelId, out var st))
                {
                    st.State = state;
                    st.DownloadedBytes = downloadedBytes;
                    st.StatusText = statusText ?? "";
                }
            }
            RaiseStateChanged();
        }

        bool CheckModelFilesPresentAndMarked(OfflineAsrModelManifest manifest, bool verifyHashes)
        {
            string modelDir = GetModelDirectory(manifest.ModelId);
            if (string.IsNullOrEmpty(modelDir) || !Directory.Exists(modelDir)) return false;

            string expectedMarker = BuildVerifiedMarkerContent(manifest);
            string markerPath = Path.Combine(modelDir, VerifiedMarkerName);
            if (!verifyHashes)
            {
                if (!File.Exists(markerPath)) return false;
                try
                {
                    string actualMarker = File.ReadAllText(markerPath, Encoding.UTF8);
                    if (!string.Equals(actualMarker, expectedMarker, StringComparison.Ordinal))
                        return false;
                }
                catch
                {
                    return false;
                }
            }

            for (int i = 0; i < manifest.Files.Count; i++)
            {
                var spec = manifest.Files[i];
                string filePath = ResolveSafeChildPath(modelDir, spec.RelativePath);
                if (!File.Exists(filePath)) return false;
                var fi = new FileInfo(filePath);
                if (fi.Length != spec.ExpectedBytes) return false;
                if (verifyHashes && !VerifyFileSha256(filePath, spec.Sha256Hex))
                    return false;
            }

            if (verifyHashes)
                WriteVerifiedMarker(markerPath, manifest);
            return true;
        }

        static bool VerifyFileSha256(string filePath, string expectedSha256)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return false;
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize);
                string actual = OfflineAsrRules.ComputeSha256Hex(fs);
                return OfflineAsrRules.VerifySha256Hex(actual, expectedSha256);
            }
            catch
            {
                return false;
            }
        }

        static string BuildVerifiedMarkerContent(OfflineAsrModelManifest manifest)
        {
            var sb = new StringBuilder();
            sb.Append("v1|").Append(manifest.ModelId);
            for (int i = 0; i < manifest.Files.Count; i++)
            {
                var f = manifest.Files[i];
                sb.Append('\n').Append(f.RelativePath).Append('|')
                  .Append(f.ExpectedBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
                  .Append(f.Sha256Hex);
            }
            return sb.ToString();
        }

        static void WriteVerifiedMarker(string markerPath, OfflineAsrModelManifest manifest)
        {
            string tmp = markerPath + ".tmp";
            File.WriteAllText(tmp, BuildVerifiedMarkerContent(manifest), Encoding.UTF8);
            PromoteAtomic(tmp, markerPath);
        }

        static void PromoteAtomic(string sourceTempPath, string destPath)
        {
            if (File.Exists(destPath))
            {
                try
                {
                    File.Replace(sourceTempPath, destPath, null);
                    return;
                }
                catch
                {
                    File.Delete(destPath);
                }
            }
            File.Move(sourceTempPath, destPath);
        }

        long ComputeModelDiskBytes(string modelId, out long finalFileBytes)
        {
            finalFileBytes = 0L;
            long partBytes = 0L;
            string dir = GetModelDirectory(modelId);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0L;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    long len = new FileInfo(file).Length;
                    if (file.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase))
                        partBytes += len;
                    else if (!file.EndsWith(VerifiedMarkerName, StringComparison.OrdinalIgnoreCase))
                        finalFileBytes += len;
                }
            }
            catch { }
            return partBytes;
        }

        string ResolveSafeChildPath(string modelDir, string relativePath)
        {
            if (!OfflineAsrRules.IsSafeRelativePath(relativePath))
                throw new InvalidOperationException("Unsafe relative path: " + relativePath);
            string combined = Path.GetFullPath(Path.Combine(modelDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            string baseFull = Path.GetFullPath(modelDir);
            if (!baseFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                baseFull += Path.DirectorySeparatorChar;
            if (!combined.StartsWith(baseFull, StringComparison.Ordinal))
                throw new InvalidOperationException("Path escapes model directory: " + relativePath);
            return combined;
        }

        void TryDeleteFileWithinRoot(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || string.IsNullOrEmpty(rootDirectory)) return;
            try
            {
                string fullFile = Path.GetFullPath(filePath);
                string fullRoot = Path.GetFullPath(rootDirectory);
                if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    fullRoot += Path.DirectorySeparatorChar;
                if (fullFile.StartsWith(fullRoot, StringComparison.Ordinal) && File.Exists(fullFile))
                    File.Delete(fullFile);
            }
            catch { }
        }

        bool DeleteDirectoryWithinRoot(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath) || string.IsNullOrEmpty(rootDirectory)) return false;
            try
            {
                string fullDir = Path.GetFullPath(dirPath);
                string fullRoot = Path.GetFullPath(rootDirectory);
                if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    fullRoot += Path.DirectorySeparatorChar;
                if (!fullDir.StartsWith(fullRoot, StringComparison.Ordinal) || !Directory.Exists(fullDir))
                    return false;
                Directory.Delete(fullDir, recursive: true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        void RaiseStateChanged()
        {
            try { StateChanged?.Invoke(); }
            catch { }
        }
    }
}
