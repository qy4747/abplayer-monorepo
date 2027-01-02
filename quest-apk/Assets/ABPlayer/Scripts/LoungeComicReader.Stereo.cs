using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Rendering;

namespace ABPlayer
{
    internal sealed partial class LoungeComicReader
    {
        const string StereoSourcePrefKey = "ABPlayer.Comic3D.SourcePref.v1";
        const int StereoOverlayCompositionDepth = 0; // Behind comicHost (-1), TopBar (-2), Popups (-5), Cursor (-7+).
        const int MaxPcBusyRetries = 12;
        const float PcRetryIntervalSeconds = 0.45f;
        const double DeviceInferTimeoutSeconds = 18.0;

        const int BakePassOnDevice = 0;
        const int BakePassPcSbs = 1;
        const int BakePassSolidColor = 2;
        const int BakePassUpscale = 3;
        const float NpuSharpenStrength = 0.38f;

        static readonly int PropDepthTex = Shader.PropertyToID("_DepthTex");
        static readonly int PropDestRect = Shader.PropertyToID("_DestRect");
        static readonly int PropFillColor = Shader.PropertyToID("_FillColor");
        static readonly int PropOnDevice3D = Shader.PropertyToID("_OnDevice3D");
        static readonly int PropDepthStrength = Shader.PropertyToID("_DepthStrength");
        static readonly int PropDepthConvergence = Shader.PropertyToID("_DepthConvergence");
        static readonly int PropDepthContrast = Shader.PropertyToID("_DepthContrast");
        static readonly int PropDepthMix = Shader.PropertyToID("_DepthMix");
        static readonly int PropStereoEyeOverride = Shader.PropertyToID("_StereoEyeOverride");
        static readonly int PropStereoConvergenceShift = Shader.PropertyToID("_StereoConvergenceShift");
        static readonly int PropStereoSharpness = Shader.PropertyToID("_StereoSharpness");
        static readonly int PropUpscaleSize = Shader.PropertyToID("_UpscaleSize");
        static readonly int PropUpscaleMode = Shader.PropertyToID("_UpscaleMode");
        static readonly int PropShowTexture = Shader.PropertyToID("_ShowTexture");
        static readonly int PropScreenZTest = Shader.PropertyToID("_ScreenZTest");

        sealed class PcStereoEntry : IDisposable
        {
            public Texture2D SbsTexture;
            public string ModelLabel = "";
            public bool Failed;
            public string Error = "";

            public void Dispose()
            {
                if (SbsTexture) UnityEngine.Object.Destroy(SbsTexture);
                SbsTexture = null;
            }
        }

        // Session opt-in 3D toggle; source preference (PC-first vs Device-only) is persisted.
        internal bool StereoEnabled { get; private set; }
        internal ComicStereoSourcePreference StereoSourcePreference { get; private set; } = ComicStereoSourcePreference.PcFirst;
        internal ComicStereoRoute ActiveStereoRoute { get; private set; } = ComicStereoRoute.None;
        internal bool IsStereoAutoFallback { get; private set; }
        internal bool IsStereoReady => stereoReady;
        internal string StereoLabel => ComicStereoRules.FormatToggleLabel(StereoEnabled, stereoReady, ActiveStereoRoute);
        internal string StereoSourceLabel => ComicStereoRules.FormatSourceButtonLabel(StereoSourcePreference, ActiveStereoRoute, IsStereoAutoFallback);
        internal OVROverlay StereoOverlay => stereoOverlay;
        internal RenderTexture StereoSbsTexture => stereoSbsRt;
        internal ComicStereoSurfaceLayout ActiveStereoLayout => activeStereoLayout;
        internal float LastAppliedStereoStrength => bakedStrength;
        internal float LastAppliedConvergence => bakedConvergence;
        internal float LastAppliedDepthContrast => bakedContrast;
        internal int CachedPcStereoCount => pcStereoCache.Count;
        internal int CachedDeviceDepthCount => deviceDepthCache.Count;

        // Unified Stereo OVROverlay (Full-SBS) + companion eye-buffer hole/fallback quad.
        GameObject stereoSurfaceRoot;
        OVROverlay stereoOverlay;
        MeshRenderer stereoQuadRenderer;
        Mesh stereoQuadMesh;
        Material stereoBakeMat;
        Material stereoQuadMat;
        RenderTexture stereoSbsRt;
        ComicStereoSurfaceLayout activeStereoLayout;
        bool stereoReady;
#if ABPLAYER_PICO
        bool bakedFlipY;
#endif
        int lastTurnDirection = 1;

        // Route 1: PC spatial-3d-server Full-SBS cache & serialized prefetch worker.
        readonly Dictionary<int, PcStereoEntry> pcStereoCache = new();
        int pcInflightIndex = -1;
        int pcRequestSession;
        UnityWebRequest pcInflightRequest;
        Coroutine pcInflightCoroutine;
        bool pcFailedForCurrent;
        string pcLastFailureReason = "";
        bool pcFallbackHintShown;
        string pcUploadUnsupportedOrigin = "";

        // Route 2: On-device (B3110 native Mono2Stereo NPU preferred on PICO Space Pro; LiteRT DA-V2 fallback).
        OnDeviceDepthController comicDepth;
        readonly Dictionary<int, RenderTexture> deviceDepthCache = new();
        int deviceInflightIndex = -1;
        double deviceInferDeadline;
        bool deviceFailedForCurrent;
        readonly Dictionary<int, PcStereoEntry> deviceNpuSbsCache = new();
        int deviceNpuInflightIndex = -1;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        System.Threading.Tasks.Task<sbyte[]> deviceNpuInflightTask;
#endif
        bool activeDeviceUsedPicoNpu;

        // Baked Route 2 settings snapshot so live calibration edits re-bake immediately without re-inference.
        float bakedStrength = OnDeviceDepthController.DefaultStereoStrength;
        float bakedConvergence = OnDeviceDepthController.DefaultConvergence;
        float bakedContrast = OnDeviceDepthController.DefaultDepthContrast;
        bool bakedSmoothing = OnDeviceDepthController.DefaultSmoothingEnabled;
        bool bakedEdgeBlend = OnDeviceDepthController.DefaultEdgeBlendEnabled;
        string lastShownStereoModel = "";

        void LoadStereoSourcePreference()
        {
            int raw = PlayerPrefs.GetInt(StereoSourcePrefKey, (int)ComicStereoSourcePreference.PcFirst);
            StereoSourcePreference = raw == (int)ComicStereoSourcePreference.DeviceOnly
                ? ComicStereoSourcePreference.DeviceOnly
                : ComicStereoSourcePreference.PcFirst;
        }

        void SaveStereoSourcePreference()
        {
            PlayerPrefs.SetInt(StereoSourcePrefKey, (int)StereoSourcePreference);
            PlayerPrefs.Save();
        }

        const string LegacyDesktopComicUploadReason = "电脑端版本过旧（请升级桌面端以使用 PC 漫画 3D）";

        bool CanUsePcSpatial() =>
            home != null &&
            home.Repository != null &&
            home.Repository.Capabilities.CanUseRtx3D &&
            network != null &&
            !string.IsNullOrEmpty(network.spatialOrigin);

        bool PageNeedsPcUpload(int index)
        {
            if (content == null || index < 0 || index >= content.Pages.Count) return false;
            var f = content.Pages[index];
            return !ComicStereoRules.TryBuildAvmSpatialPhotoPath(f.Url, f.Entry, ComicStereoRules.PcMaxEdge, out _);
        }

        bool IsPcUploadUnsupportedForCurrentOrigin()
        {
            if (home?.Repository?.Capabilities?.IsLegacyDesktopForComicUpload == true) return true;
            return network != null &&
                   !string.IsNullOrEmpty(network.spatialOrigin) &&
                   string.Equals(pcUploadUnsupportedOrigin, network.spatialOrigin, StringComparison.OrdinalIgnoreCase);
        }

        bool CanUsePcForPage(int index) =>
            CanUsePcSpatial() && (!PageNeedsPcUpload(index) || !IsPcUploadUnsupportedForCurrentOrigin());

        bool CanUsePcForCurrentView(bool pair) =>
            CanUsePcForPage(page) && (!pair || CanUsePcForPage(page + 1));

        string DescribePcUnavailableReason(bool pair = false)
        {
            if (home == null || home.Repository == null) return "电脑 3D 服务未连接";
            var caps = home.Repository.Capabilities;
            if (!caps.IsSpatialConfigured) return "未开启电脑 PC 3D 转换";
            if (!caps.IsSpatialOnline) return "电脑 PC 3D 服务未启动";
            if (!string.IsNullOrEmpty(caps.ConversionError)) return caps.ConversionError;
            bool needsUpload = PageNeedsPcUpload(page) || (pair && PageNeedsPcUpload(page + 1));
            if (needsUpload && IsPcUploadUnsupportedForCurrentOrigin()) return LegacyDesktopComicUploadReason;
            return "PC 3D 暂不可用";
        }

        internal void ToggleStereo()
        {
            if (!open || webtoon) return;
            if (StereoEnabled)
            {
                ResetStereo(release: true);
                RenderCurrentPages();
                ToolbarChanged?.Invoke();
                return;
            }
            LoadStereoSourcePreference();
            StereoEnabled = true;
            pcFailedForCurrent = false;
            deviceFailedForCurrent = false;
            pcFallbackHintShown = false;
            pcLastFailureReason = "";
            ActiveStereoRoute = ComicStereoRoute.None;
            IsStereoAutoFallback = false;
            dirty = true;
            ToolbarChanged?.Invoke();
        }

        internal void ToggleStereoSource()
        {
            if (!open || webtoon || !StereoEnabled) return;
            var next = StereoSourcePreference == ComicStereoSourcePreference.PcFirst
                ? ComicStereoSourcePreference.DeviceOnly
                : ComicStereoSourcePreference.PcFirst;
            StereoSourcePreference = next;
            SaveStereoSourcePreference();
            pcFailedForCurrent = false;
            deviceFailedForCurrent = false;
            pcFallbackHintShown = false;
            pcLastFailureReason = "";

            if (next == ComicStereoSourcePreference.DeviceOnly)
            {
                AbortPcInflight();
                ShowHint("已切换为端侧离线 3D", 1.8f);
            }
            else
            {
                // Allow a manual retry if the user upgraded desktop since an earlier runtime 404 breaker trip.
                pcUploadUnsupportedOrigin = "";
                bool pair = Spread && page + 1 < TotalPages;
                if (!CanUsePcForCurrentView(pair))
                {
                    ShowHint(DescribePcUnavailableReason(pair) + "，当前自动使用端侧 3D", 2.6f);
                }
                else
                {
                    CancelDeviceInflight();
                    ShowHint("已切换为 PC 3D 优先", 1.8f);
                }
            }

            InvalidatePresentedStereo();
            dirty = true;
            ToolbarChanged?.Invoke();
        }

        void ClearStereoChapterCaches()
        {
            AbortPcInflight();
            CancelDeviceInflight();
            ClearPcStereoCache();
            ClearDeviceDepthCache();
            pcFailedForCurrent = false;
            deviceFailedForCurrent = false;
            pcLastFailureReason = "";
            InvalidatePresentedStereo();
        }

        void OnPageOrModeChangedStereo()
        {
            if (!StereoEnabled) return;
            if (webtoon)
            {
                ResetStereo(release: true);
                return;
            }
            pcFailedForCurrent = false;
            deviceFailedForCurrent = false;
            pcLastFailureReason = "";
            PruneStereoCachesForCurrentWindow();

            // Abort PC request only if it is no longer targeting a visible page or desired next prefetch.
            if (pcInflightIndex >= 0 && !ComicStereoRules.ShouldRetainCachedPage(pcInflightIndex, page, Spread))
                AbortPcInflight();
            // Cancel device inference only if it is no longer relevant to the active window.
            if (deviceInflightIndex >= 0 && !ComicStereoRules.ShouldRetainCachedPage(deviceInflightIndex, page, Spread))
                CancelDeviceInflight();
            if (deviceNpuInflightIndex >= 0 && !ComicStereoRules.ShouldRetainCachedPage(deviceNpuInflightIndex, page, Spread))
                CancelDeviceNpuInflight();

            // Fast path: when target page(s) are already in warm 3D cache, bake directly into the live
            // Stereo OVROverlay so 3D slides smoothly at 90Hz without flashing back to 2D or pausing the layer.
            if (TryPresentCachedStereoImmediately())
                return;

            InvalidatePresentedStereo();
        }

        bool TryPresentCachedStereoImmediately()
        {
            if (!open || content == null || webtoon || (mode == 0 && !autoDecided)) return false;

            bool pair = Spread && page + 1 < TotalPages;
            var mono0 = pages?.Get(page);
            var mono1 = pair ? pages?.Get(page + 1) : null;
            if (!mono0 || (pair && !mono1)) return false;

            bool pcReady = CanUsePcForCurrentView(pair);
            bool deviceCapable = SystemInfo.supportsAsyncGPUReadback;
            var decision = ComicStereoRules.ResolveRoute(
                StereoSourcePreference,
                pcAvailable: pcReady,
                pcFailedForPage: false,
                deviceAvailable: deviceCapable,
                deviceFailedForPage: false);

            int idx0 = page;
            int idx1 = pair ? page + 1 : -1;

            if (decision.Route == ComicStereoRoute.PcSbs)
            {
                bool has0 = pcStereoCache.TryGetValue(idx0, out var e0) && e0 != null && !e0.Failed && e0.SbsTexture;
                bool has1 = !pair || (pcStereoCache.TryGetValue(idx1, out var e1) && e1 != null && !e1.Failed && e1.SbsTexture);
                if (!has0 || !has1) return false;
                var sbs1 = pair ? pcStereoCache[idx1].SbsTexture : null;
                if (!BakeAndPresentPcSbs(e0.SbsTexture, sbs1, mono0, mono1, pair)) return false;
                ActiveStereoRoute = ComicStereoRoute.PcSbs;
                IsStereoAutoFallback = false;
                PumpPcPrefetch();
                return true;
            }

            if (decision.Route == ComicStereoRoute.OnDevice)
            {
                Texture2D sbs1 = null;
                if (CanUsePicoMono2StereoComic() &&
                    TryGetValidNpuSbs(idx0, out var npu0) &&
                    (!pair || TryGetValidNpuSbs(idx1, out sbs1)))
                {
                    OnDeviceDepthController.ReadEffectiveSettings(
                        out float strength, out float convergence, out _, out _, out _, out _);
                    bakedStrength = strength;
                    bakedConvergence = convergence;
                    if (!BakeAndPresentPcSbs(npu0, sbs1, mono0, mono1, pair, ComputeNpuConvergenceShift(convergence), NpuSharpenStrength))
                        return false;
                    activeDeviceUsedPicoNpu = true;
                    ActiveStereoRoute = ComicStereoRoute.OnDevice;
                    IsStereoAutoFallback = decision.IsAutoFallback;
                    PumpDevicePicoNpuPrefetch();
                    return true;
                }

                RenderTexture d1 = null;
                if (TryGetValidCachedDepth(idx0, out var depth0) &&
                    (!pair || TryGetValidCachedDepth(idx1, out d1)))
                {
                    if (!BakeAndPresentOnDevice(mono0, mono1, depth0, d1, pair)) return false;
                    activeDeviceUsedPicoNpu = false;
                    ActiveStereoRoute = ComicStereoRoute.OnDevice;
                    IsStereoAutoFallback = decision.IsAutoFallback;
                    PumpDevicePrefetch();
                    return true;
                }
            }

            return false;
        }

        void InvalidatePresentedStereo()
        {
            bool wasReady = stereoReady;
            stereoReady = false;
            HideStereoDisplay();
            if (wasReady) dirty = true;
        }

        void ResetStereo(bool release)
        {
            AbortPcInflight();
            CancelDeviceInflight();
            ClearPcStereoCache();
            ClearDeviceDepthCache();
            stereoReady = false;
            ActiveStereoRoute = ComicStereoRoute.None;
            IsStereoAutoFallback = false;
            pcFailedForCurrent = false;
            deviceFailedForCurrent = false;
            pcFallbackHintShown = false;
            pcLastFailureReason = "";
            lastShownStereoModel = "";
            HideStereoDisplay();
            dirty = true;

            if (!release) return;
            StereoEnabled = false;
            if (comicDepth)
            {
                comicDepth.Deactivate();
                Destroy(comicDepth);
                comicDepth = null;
            }
            ReleaseStereoDisplay();
        }

        void TickStereo()
        {
            if (!StereoEnabled || !open || content == null || webtoon) return;
            if (mode == 0 && !autoDecided) return;

            try
            {
                bool pair = Spread && page + 1 < TotalPages;
                var mono0 = pages?.Get(page);
                var mono1 = pair ? pages?.Get(page + 1) : null;
                if (!mono0 || (pair && !mono1))
                {
                    if (!string.IsNullOrEmpty(pages?.Error(page)) || (pair && !string.IsNullOrEmpty(pages?.Error(page + 1))))
                        FallbackAllStereoTo2D("漫画页加载失败，已恢复 2D");
                    return;
                }

                bool pcReady = CanUsePcForCurrentView(pair);
                bool deviceCapable = SystemInfo.supportsAsyncGPUReadback;
                var decision = ComicStereoRules.ResolveRoute(
                    StereoSourcePreference,
                    pcAvailable: pcReady,
                    pcFailedForPage: pcFailedForCurrent,
                    deviceAvailable: deviceCapable,
                    deviceFailedForPage: deviceFailedForCurrent);

                if (decision.Route == ComicStereoRoute.None)
                {
                    FallbackAllStereoTo2D("漫画 3D 暂不可用，已恢复 2D");
                    return;
                }

#if ABPLAYER_PICO
                if (stereoReady && bakedFlipY != PicoUiOrientation.FlipY)
                    InvalidatePresentedStereo();
#endif
                // If we are already displaying the requested route, handle live settings + background prefetch.
                if (stereoReady && ActiveStereoRoute == decision.Route)
                {
                    if (!stereoSbsRt || !stereoSbsRt.IsCreated())
                    {
                        InvalidatePresentedStereo();
                        return;
                    }
                    if (decision.Route == ComicStereoRoute.OnDevice)
                        RefreshLiveDeviceSettingsIfNeeded(mono0, mono1, pair);
                    UpdateStereoDisplayRuntimeState();
                    if (decision.Route == ComicStereoRoute.PcSbs)
                        PumpPcPrefetch();
                    else
                        PumpDevicePrefetch();
                    return;
                }

                if (decision.Route == ComicStereoRoute.PcSbs)
                {
                    IsStereoAutoFallback = false;
                    TickPcStereoRoute(mono0, mono1, pair);
                }
                else
                {
                    if (decision.IsAutoFallback && !pcFallbackHintShown)
                    {
                        pcFallbackHintShown = true;
                        string why = !string.IsNullOrEmpty(pcLastFailureReason) ? pcLastFailureReason : DescribePcUnavailableReason(pair);
                        ShowHint(why + "，已自动切至端侧 3D", 2.4f);
                    }
                    IsStereoAutoFallback = decision.IsAutoFallback;
                    TickDeviceStereoRoute(mono0, mono1, pair);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ComicStereo] 3D error: " + e.Message);
                FallbackAllStereoTo2D("漫画 3D 暂不可用，已恢复 2D");
            }
        }

        void FallbackAllStereoTo2D(string hint)
        {
            ResetStereo(release: true);
            RenderCurrentPages();
            ShowHint(hint, 2.4f);
            ToolbarChanged?.Invoke();
        }

        // ------------------------------------------------------------------
        // Route 1: PC spatial-3d-server Full-SBS + next-page prefetch
        // ------------------------------------------------------------------

        void TickPcStereoRoute(Texture2D mono0, Texture2D mono1, bool pair)
        {
            int idx0 = page;
            int idx1 = pair ? page + 1 : -1;

            bool has0 = pcStereoCache.TryGetValue(idx0, out var entry0) && entry0 != null && entry0.SbsTexture;
            bool has1 = !pair || (pcStereoCache.TryGetValue(idx1, out var entry1) && entry1 != null && entry1.SbsTexture);

            if ((entry0 != null && entry0.Failed) || (pair && pcStereoCache.TryGetValue(idx1, out var fail1) && fail1 != null && fail1.Failed))
            {
                pcLastFailureReason = (entry0 != null && entry0.Failed) ? entry0.Error
                    : (pcStereoCache.TryGetValue(idx1, out var f1) && f1 != null ? f1.Error : "PC 3D 生成失败");
                pcFailedForCurrent = true;
                return;
            }

            if (has0 && has1)
            {
                var sbs1 = pair ? pcStereoCache[idx1].SbsTexture : null;
                if (BakeAndPresentPcSbs(entry0.SbsTexture, sbs1, mono0, mono1, pair))
                {
                    ActiveStereoRoute = ComicStereoRoute.PcSbs;
                    IsStereoAutoFallback = false;
                    string modelTag = !string.IsNullOrEmpty(entry0.ModelLabel) ? entry0.ModelLabel : "PC 3D";
                    if (lastShownStereoModel != modelTag)
                    {
                        lastShownStereoModel = modelTag;
                        ShowHint("PC 3D · " + modelTag + "（Stereo OVROverlay）", 1.8f);
                    }
                    ToolbarChanged?.Invoke();
                    PumpPcPrefetch();
                }
                else
                {
                    pcLastFailureReason = "PC 3D 双目合成失败";
                    pcFailedForCurrent = true;
                }
                return;
            }

            int needed = !has0 ? idx0 : idx1;
            if (pcInflightIndex == needed && pcInflightCoroutine != null)
                return;

            // Prioritize visible pages ahead of any background prefetch.
            if (pcInflightIndex >= 0 && !ComicStereoRules.IsVisiblePage(pcInflightIndex, page, Spread))
                AbortPcInflight();

            if (pcInflightCoroutine == null)
                StartPcFetch(needed, isPrefetch: false);
        }

        void PumpPcPrefetch()
        {
            if (pcInflightCoroutine != null || !CanUsePcSpatial() || content == null) return;
            var targets = ComicStereoRules.ResolvePrefetchIndices(page, TotalPages, Spread, lastTurnDirection);
            for (int i = 0; i < targets.Length; i++)
            {
                int idx = targets[i];
                if (pcStereoCache.ContainsKey(idx)) continue;
                if (!CanUsePcForPage(idx)) continue;
                var file = content.Pages[idx];
                bool isAvmPhoto = ComicStereoRules.TryBuildAvmSpatialPhotoPath(file.Url, file.Entry, ComicStereoRules.PcMaxEdge, out _);
                if (!isAvmPhoto && pages.GetRawBytes(idx) == null) continue;
                StartPcFetch(idx, isPrefetch: true);
                return;
            }
        }

        void StartPcFetch(int targetIndex, bool isPrefetch)
        {
            if (content == null || targetIndex < 0 || targetIndex >= content.Pages.Count) return;
            int session = ++pcRequestSession;
            pcInflightIndex = targetIndex;
            pcInflightCoroutine = StartCoroutine(FetchPcFullSbsRoutine(targetIndex, session, isPrefetch));
        }

        void AbortPcInflight()
        {
            pcRequestSession++;
            pcInflightIndex = -1;
            if (pcInflightRequest != null)
            {
                try { pcInflightRequest.Abort(); } catch { }
                pcInflightRequest = null;
            }
            if (pcInflightCoroutine != null)
            {
                StopCoroutine(pcInflightCoroutine);
                pcInflightCoroutine = null;
            }
        }

        IEnumerator FetchPcFullSbsRoutine(int targetIndex, int session, bool isPrefetch)
        {
            if (content == null || targetIndex < 0 || targetIndex >= content.Pages.Count)
            {
                if (pcRequestSession == session) { pcInflightIndex = -1; pcInflightCoroutine = null; }
                yield break;
            }

            var file = content.Pages[targetIndex];
            bool useAvmGet = ComicStereoRules.TryBuildAvmSpatialPhotoPath(file.Url, file.Entry, ComicStereoRules.PcMaxEdge, out string avmPath);
            byte[] uploadBytes = null;
            if (!useAvmGet)
            {
                uploadBytes = pages?.GetRawBytes(targetIndex);
                if (uploadBytes == null || uploadBytes.Length == 0)
                {
                    LoungeFile resolved = null;
                    string resolveErr = "";
                    yield return file.Resolve((f, e) => { resolved = f; resolveErr = e; });
                    if (pcRequestSession != session || !StereoEnabled) yield break;
                    if (resolved != null)
                        yield return LoungeIO.Run(() => LoungeIO.Bytes(resolved, true), (b, e) => { uploadBytes = b; resolveErr = e; });
                    if (pcRequestSession != session || !StereoEnabled) yield break;
                    if (uploadBytes == null || uploadBytes.Length == 0)
                    {
                        RecordPcFailure(targetIndex, string.IsNullOrEmpty(resolveErr) ? "漫画页原图不可读" : resolveErr, isPrefetch);
                        FinishPcInflight(session);
                        yield break;
                    }
                }
            }

            string path = useAvmGet ? avmPath : ComicStereoRules.BuildUploadSpatialPhotoPath(ComicStereoRules.PcMaxEdge);
            string url = CatalogTransport.Url(network.spatialOrigin, path);
            string token = network.Connections.TokenForRequest(network.avmOrigin, url);

            for (int attempt = 0; ; attempt++)
            {
                if (pcRequestSession != session || !StereoEnabled) yield break;
                if (!CanUsePcForPage(targetIndex))
                {
                    RecordPcFailure(targetIndex, DescribePcUnavailableReason(Spread && page + 1 < TotalPages), isPrefetch);
                    FinishPcInflight(session);
                    yield break;
                }

                UnityWebRequest req;
                if (useAvmGet)
                {
                    var options = DownloadedTextureParams.Default;
                    options.readable = false;
                    options.mipmapChain = false;
                    req = UnityWebRequestTexture.GetTexture(url, options);
                }
                else
                {
                    req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST);
                    req.uploadHandler = new UploadHandlerRaw(uploadBytes) { contentType = "application/octet-stream" };
                    req.downloadHandler = new DownloadHandlerTexture(readable: false);
                }

                using (req)
                {
                    pcInflightRequest = req;
                    req.timeout = 90;
                    req.redirectLimit = 0;
                    if (!string.IsNullOrEmpty(token)) req.SetRequestHeader("X-Access-Token", token);

                    yield return req.SendWebRequest();
                    if (pcRequestSession != session || !StereoEnabled)
                    {
                        if (pcInflightRequest == req) pcInflightRequest = null;
                        yield break;
                    }
                    if (pcInflightRequest == req) pcInflightRequest = null;

                    long code = req.responseCode;
                    Texture2D sbsTex = req.result == UnityWebRequest.Result.Success
                        ? DownloadHandlerTexture.GetContent(req)
                        : null;

                    if (!sbsTex && code == 429 && attempt < MaxPcBusyRetries)
                    {
                        yield return new WaitForSecondsRealtime(PcRetryIntervalSeconds);
                        continue;
                    }

                    var monoRef = pages?.Get(targetIndex);
                    int monoW = monoRef ? monoRef.width : file.Width;
                    int monoH = monoRef ? monoRef.height : file.Height;
                    if (!sbsTex || !ComicStereoRules.IsValidFullSbsDimensions(sbsTex.width, sbsTex.height, monoW, monoH))
                    {
                        if (sbsTex) Destroy(sbsTex);
                        if (!sbsTex && ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet, code))
                        {
                            pcUploadUnsupportedOrigin = network != null ? (network.spatialOrigin ?? "") : "";
                            pcLastFailureReason = LegacyDesktopComicUploadReason;
                        }
                        RecordPcFailure(targetIndex, PcComicFailureReason(code, useAvmGet), isPrefetch);
                        FinishPcInflight(session);
                        yield break;
                    }

                    sbsTex.wrapMode = TextureWrapMode.Clamp;
                    sbsTex.filterMode = FilterMode.Bilinear;
                    sbsTex.name = "Comic PC SBS " + targetIndex;

                    if (pcStereoCache.TryGetValue(targetIndex, out var old) && old != null)
                        old.Dispose();
                    pcStereoCache[targetIndex] = new PcStereoEntry
                    {
                        SbsTexture = sbsTex,
                        ModelLabel = req.GetResponseHeader("X-Photo-Model") switch
                        {
                            "v3" => "精细 V3",
                            "v2" => "标准 V2",
                            _ => "Full-SBS"
                        }
                    };
                    FinishPcInflight(session);
                    yield break;
                }
            }
        }

        void RecordPcFailure(int targetIndex, string reason, bool isPrefetch)
        {
            if (pcStereoCache.TryGetValue(targetIndex, out var old) && old != null)
                old.Dispose();
            pcStereoCache[targetIndex] = new PcStereoEntry { Failed = true, Error = reason };
            if (!isPrefetch && ComicStereoRules.IsVisiblePage(targetIndex, page, Spread))
            {
                pcLastFailureReason = reason;
                pcFailedForCurrent = true;
            }
        }

        void FinishPcInflight(int session)
        {
            if (pcRequestSession != session) return;
            pcInflightIndex = -1;
            pcInflightCoroutine = null;
        }

        static string PcComicFailureReason(long code, bool useAvmGet) =>
            ComicStereoRules.IsUnsupportedUploadEndpointStatus(useAvmGet, code)
                ? LegacyDesktopComicUploadReason
                : code switch
                {
                    401 or 403 => "电脑连接授权失效",
                    404 => "电脑端版本过旧或图片已变动",
                    413 => "漫画页尺寸超过 PC 限制",
                    422 => "漫画页格式不受 PC 支持",
                    424 => "电脑端尚未下载图片 3D 模型",
                    429 => "PC 3D 服务正忙",
                    _ => "PC 3D 服务不可用"
                };

        void ClearPcStereoCache()
        {
            foreach (var kv in pcStereoCache) kv.Value?.Dispose();
            pcStereoCache.Clear();
        }

        // ------------------------------------------------------------------
        // Route 2: On-device (B3110 native Mono2Stereo NPU preferred; LiteRT DA-V2 fallback)
        // ------------------------------------------------------------------

        static bool CanUsePicoMono2StereoComic()
        {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            var player = MyVulkanSurfacePlugin.Instance;
            return player != null && player.IsPicoMono2StereoPreferredAndAvailable;
#else
            return false;
#endif
        }

        bool IsNpuFailed(int idx) =>
            deviceNpuSbsCache.TryGetValue(idx, out var e) && e != null && e.Failed;

        bool TryGetValidNpuSbs(int idx, out Texture2D tex)
        {
            if (deviceNpuSbsCache.TryGetValue(idx, out var e) && e != null && !e.Failed && e.SbsTexture)
            {
                tex = e.SbsTexture;
                return true;
            }
            tex = null;
            return false;
        }

        void TickDeviceStereoRoute(Texture2D mono0, Texture2D mono1, bool pair)
        {
            int idx0 = page;
            int idx1 = pair ? page + 1 : -1;

            if (CanUsePicoMono2StereoComic() && !IsNpuFailed(idx0) && (!pair || !IsNpuFailed(idx1)))
            {
                if (TickDevicePicoNpuRoute(mono0, mono1, pair, idx0, idx1))
                    return;
            }

            activeDeviceUsedPicoNpu = false;
            bool has0 = TryGetValidCachedDepth(idx0, out var depth0);
            RenderTexture depth1 = null;
            bool has1 = !pair || TryGetValidCachedDepth(idx1, out depth1);

            if (has0 && has1)
            {
                if (BakeAndPresentOnDevice(mono0, mono1, depth0, depth1, pair))
                {
                    ActiveStereoRoute = ComicStereoRoute.OnDevice;
                    string modelTag = comicDepth && comicDepth.IsUsingStaticPhotoModel ? "DA-V2 392" : "端侧 3D";
                    if (lastShownStereoModel != modelTag && !IsStereoAutoFallback)
                    {
                        lastShownStereoModel = modelTag;
                        ShowHint("端侧 3D · " + modelTag + "（Stereo OVROverlay）", 1.8f);
                    }
                    ToolbarChanged?.Invoke();
                    PumpDevicePrefetch();
                }
                else
                {
                    deviceFailedForCurrent = true;
                }
                return;
            }

            // Poll in-flight native inference first.
            if (deviceInflightIndex >= 0)
            {
                if (!PollDeviceInflight())
                {
                    if (ComicStereoRules.IsVisiblePage(deviceInflightIndex, page, Spread))
                        deviceFailedForCurrent = true;
                    CancelDeviceInflight();
                }
                return;
            }

            int needed = !has0 ? idx0 : idx1;
            var neededTex = needed == idx0 ? mono0 : mono1;
            if (!StartDeviceDepthInference(needed, neededTex))
                deviceFailedForCurrent = true;
        }

        bool TickDevicePicoNpuRoute(Texture2D mono0, Texture2D mono1, bool pair, int idx0, int idx1)
        {
            PollDeviceNpuInflight();

            bool has0 = TryGetValidNpuSbs(idx0, out var sbs0);
            Texture2D sbs1 = null;
            bool has1 = !pair || TryGetValidNpuSbs(idx1, out sbs1);

            if (IsNpuFailed(idx0) || (pair && IsNpuFailed(idx1)))
                return false;

            if (has0 && has1)
            {
                OnDeviceDepthController.ReadEffectiveSettings(
                    out float strength, out float convergence, out _, out _, out _, out _);
                bakedStrength = strength;
                bakedConvergence = convergence;
                float convShift = ComputeNpuConvergenceShift(convergence);
                if (BakeAndPresentPcSbs(sbs0, sbs1, mono0, mono1, pair, convShift, NpuSharpenStrength))
                {
                    activeDeviceUsedPicoNpu = true;
                    ActiveStereoRoute = ComicStereoRoute.OnDevice;
                    const string modelTag = "原生 NPU";
                    if (lastShownStereoModel != modelTag && !IsStereoAutoFallback)
                    {
                        lastShownStereoModel = modelTag;
                        ShowHint("端侧 3D · 原生 NPU（硬件合成层）", 1.8f);
                    }
                    ToolbarChanged?.Invoke();
                    PumpDevicePicoNpuPrefetch();
                    return true;
                }
                RecordDeviceNpuFailure(idx0);
                return false;
            }

            if (deviceNpuInflightIndex >= 0)
                return true;

            int needed = !has0 ? idx0 : idx1;
            var neededTex = needed == idx0 ? mono0 : mono1;
            if (!StartDeviceNpuInference(needed, neededTex))
            {
                RecordDeviceNpuFailure(needed);
                return false;
            }
            return true;
        }

        static float ComputeNpuConvergenceShift(float convergence) =>
            (Mathf.Clamp(convergence, OnDeviceDepthController.MinConvergence, OnDeviceDepthController.MaxConvergence)
                - OnDeviceDepthController.DefaultConvergence) * 0.04f;

        void PumpDevicePicoNpuPrefetch()
        {
            PollDeviceNpuInflight();
            if (deviceNpuInflightIndex >= 0 || content == null || !CanUsePicoMono2StereoComic()) return;
            var targets = ComicStereoRules.ResolvePrefetchIndices(page, TotalPages, Spread, lastTurnDirection);
            for (int i = 0; i < targets.Length; i++)
            {
                int idx = targets[i];
                if (deviceNpuSbsCache.ContainsKey(idx)) continue;
                var tex = pages?.Get(idx);
                if (!tex) continue;
                StartDeviceNpuInference(idx, tex);
                return;
            }
        }

        bool StartDeviceNpuInference(int targetIndex, Texture2D sourceTex)
        {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            var player = MyVulkanSurfacePlugin.Instance;
            if (!player || !player.IsPicoMono2StereoPreferredAndAvailable || !sourceTex) return false;
            if (!TryExtractComicRgbaForMono2Stereo(sourceTex, out sbyte[] rgba, out int inW, out int inH))
                return false;
            OnDeviceDepthController.ReadEffectiveSettings(out float strength, out _, out _, out _, out _, out _);
            deviceNpuInflightIndex = targetIndex;
            deviceNpuInflightTask = System.Threading.Tasks.Task.Run(() =>
                player.InferPicoMono2StereoPhoto(rgba, inW, inH, strength));
            return true;
#else
            return false;
#endif
        }

        void PollDeviceNpuInflight()
        {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            if (deviceNpuInflightIndex < 0 || deviceNpuInflightTask == null) return;
            if (!deviceNpuInflightTask.IsCompleted) return;
            int finishedIdx = deviceNpuInflightIndex;
            var task = deviceNpuInflightTask;
            deviceNpuInflightIndex = -1;
            deviceNpuInflightTask = null;

            sbyte[] packet = !task.IsFaulted && !task.IsCanceled ? task.Result : null;
            if (TryDecodeComicMono2StereoPacket(packet, out Texture2D sbsTex))
            {
                if (deviceNpuSbsCache.TryGetValue(finishedIdx, out var old) && old != null) old.Dispose();
                deviceNpuSbsCache[finishedIdx] = new PcStereoEntry { SbsTexture = sbsTex, ModelLabel = "原生 NPU" };
            }
            else
            {
                RecordDeviceNpuFailure(finishedIdx);
            }
#endif
        }

        void RecordDeviceNpuFailure(int idx)
        {
            if (deviceNpuSbsCache.TryGetValue(idx, out var old) && old != null) old.Dispose();
            deviceNpuSbsCache[idx] = new PcStereoEntry { Failed = true };
        }

        void CancelDeviceNpuInflight()
        {
            deviceNpuInflightIndex = -1;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            deviceNpuInflightTask = null;
#endif
        }

        void ClearDeviceNpuCache()
        {
            foreach (var kv in deviceNpuSbsCache) kv.Value?.Dispose();
            deviceNpuSbsCache.Clear();
            activeDeviceUsedPicoNpu = false;
        }

#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        bool EnsureStereoBakeMaterial()
        {
            if (stereoBakeMat) return true;
            var sh = Resources.Load<Shader>("Shaders/ABPlayerComicStereo");
            if (!sh || !sh.isSupported) return false;
            stereoBakeMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            return true;
        }

        bool TryExtractComicRgbaForMono2Stereo(Texture2D source, out sbyte[] rgba, out int width, out int height)
        {
            rgba = null;
            width = 0;
            height = 0;
            if (!source || source.width <= 0 || source.height <= 0) return false;
            if (!ComicStereoRules.ComputePicoMono2StereoInputSize(source.width, source.height, out int w, out int h))
                return false;

            RenderTexture prevActive = RenderTexture.active;
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Texture2D readable = null;
            try
            {
                bool exactSame = w == source.width && h == source.height;
                bool oddPadOnly = !exactSame && w >= source.width && h >= source.height
                    && (w - source.width) <= 1 && (h - source.height) <= 1;
                bool wantUpscale = !exactSame && !oddPadOnly && (w > source.width || h > source.height);
                if ((oddPadOnly || wantUpscale) && EnsureStereoBakeMaterial())
                {
                    stereoBakeMat.SetVector(PropUpscaleSize, new Vector4(source.width, source.height, w, h));
                    stereoBakeMat.SetFloat(PropUpscaleMode, oddPadOnly ? 1f : 0f);
                    Graphics.Blit(source, rt, stereoBakeMat, BakePassUpscale);
                }
                else
                {
                    Graphics.Blit(source, rt);
                }
                RenderTexture.active = rt;
                readable = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false, linear: false);
                readable.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                readable.Apply(false, false);
                rgba = readable.GetRawTextureData<sbyte>().ToArray();
                if (rgba == null || rgba.Length < w * h * 4) return false;
                width = w;
                height = h;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PicoMono2Stereo] Comic RGBA extract failed: " + e.Message);
                return false;
            }
            finally
            {
                RenderTexture.active = prevActive;
                if (readable) Destroy(readable);
                if (rt) RenderTexture.ReleaseTemporary(rt);
            }
        }

        static bool TryDecodeComicMono2StereoPacket(sbyte[] packet, out Texture2D texture)
        {
            texture = null;
            if (packet == null || packet.Length <= 8) return false;
            int sbsW = (byte)packet[0] | ((byte)packet[1] << 8) | ((byte)packet[2] << 16) | ((byte)packet[3] << 24);
            int sbsH = (byte)packet[4] | ((byte)packet[5] << 8) | ((byte)packet[6] << 16) | ((byte)packet[7] << 24);
            if (sbsW < 200 || sbsH < 100 || sbsW > 4096 || sbsH > 2048 || (sbsW & 1) != 0) return false;
            long expected = 8L + (long)sbsW * (long)sbsH * 4L;
            if (packet.Length < expected) return false;
            Texture2D tex = null;
            try
            {
                tex = new Texture2D(sbsW, sbsH, TextureFormat.RGBA32, mipChain: false, linear: false);
                tex.filterMode = FilterMode.Bilinear;
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.SetPixelData(packet, 0, 8);
                tex.Apply(false, true);
                texture = tex;
                return true;
            }
            catch (Exception e)
            {
                if (tex) Destroy(tex);
                Debug.LogWarning("[PicoMono2Stereo] Comic SBS upload failed: " + e.Message);
                return false;
            }
        }
#endif

        void PumpDevicePrefetch()
        {
            if (activeDeviceUsedPicoNpu)
            {
                PumpDevicePicoNpuPrefetch();
                return;
            }
            if (deviceInflightIndex >= 0)
            {
                if (!PollDeviceInflight()) CancelDeviceInflight();
                return;
            }
            if (content == null || !SystemInfo.supportsAsyncGPUReadback) return;
            var targets = ComicStereoRules.ResolvePrefetchIndices(page, TotalPages, Spread, lastTurnDirection);
            for (int i = 0; i < targets.Length; i++)
            {
                int idx = targets[i];
                if (TryGetValidCachedDepth(idx, out _)) continue;
                var tex = pages?.Get(idx);
                if (!tex) continue;
                StartDeviceDepthInference(idx, tex);
                return;
            }
        }

        bool StartDeviceDepthInference(int targetIndex, Texture2D sourceTex)
        {
            if (!sourceTex || !SystemInfo.supportsAsyncGPUReadback) return false;
            if (!comicDepth)
                comicDepth = comicHost.Root.gameObject.AddComponent<OnDeviceDepthController>();
            if (!comicDepth.SubmitPhoto(sourceTex, highQualityStatic: true))
                return false;
            deviceInflightIndex = targetIndex;
            deviceInferDeadline = Time.realtimeSinceStartupAsDouble + DeviceInferTimeoutSeconds;
            return true;
        }

        bool PollDeviceInflight()
        {
            if (deviceInflightIndex < 0) return true;
            if (!comicDepth || !comicDepth.IsActive || Time.realtimeSinceStartupAsDouble > deviceInferDeadline)
                return false;
            var depth = comicDepth.ActiveDepthTexture;
            if (!depth) return true;
            if (!depth.IsCreated()) return false;

            int finishedIdx = deviceInflightIndex;
            deviceInflightIndex = -1;
            deviceInferDeadline = 0;

            var cached = CloneDepthTexture(depth);
            comicDepth.ClearPhoto();
            if (!cached) return false;

            if (deviceDepthCache.TryGetValue(finishedIdx, out var old) && old)
                ReleaseCachedDepth(old);
            deviceDepthCache[finishedIdx] = cached;
            return true;
        }

        void CancelDeviceInflight()
        {
            deviceInflightIndex = -1;
            deviceInferDeadline = 0;
            if (comicDepth) comicDepth.ClearPhoto();
            CancelDeviceNpuInflight();
        }

        bool TryGetValidCachedDepth(int index, out RenderTexture rt)
        {
            if (deviceDepthCache.TryGetValue(index, out rt) && rt && rt.IsCreated())
                return true;
            if (rt)
            {
                ReleaseCachedDepth(rt);
                deviceDepthCache.Remove(index);
            }
            rt = null;
            return false;
        }

        static RenderTexture CloneDepthTexture(RenderTexture src)
        {
            if (!src || !src.IsCreated()) return null;
            var dst = new RenderTexture(src.descriptor)
            {
                name = "Comic Depth Cache",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false,
                hideFlags = HideFlags.HideAndDontSave
            };
            if (!dst.Create())
            {
                Destroy(dst);
                return null;
            }
            if ((SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) != 0)
            {
                Graphics.CopyTexture(src, dst);
            }
            else
            {
                var prev = RenderTexture.active;
                try { Graphics.Blit(src, dst); }
                finally { RenderTexture.active = prev; }
            }
            return dst;
        }

        static void ReleaseCachedDepth(RenderTexture rt)
        {
            if (!rt) return;
            if (RenderTexture.active == rt) RenderTexture.active = null;
            rt.Release();
            Destroy(rt);
        }

        void ClearDeviceDepthCache()
        {
            foreach (var kv in deviceDepthCache) ReleaseCachedDepth(kv.Value);
            deviceDepthCache.Clear();
            ClearDeviceNpuCache();
        }

        void PruneStereoCachesForCurrentWindow()
        {
            if (pcStereoCache.Count > 0)
            {
                var evictPc = new List<int>();
                foreach (var kv in pcStereoCache)
                    if (!ComicStereoRules.ShouldRetainCachedPage(kv.Key, page, Spread))
                        evictPc.Add(kv.Key);
                for (int i = 0; i < evictPc.Count; i++)
                {
                    pcStereoCache[evictPc[i]]?.Dispose();
                    pcStereoCache.Remove(evictPc[i]);
                }
            }

            if (deviceNpuSbsCache.Count > 0)
            {
                var evictNpu = new List<int>();
                foreach (var kv in deviceNpuSbsCache)
                    if (!ComicStereoRules.ShouldRetainCachedPage(kv.Key, page, Spread))
                        evictNpu.Add(kv.Key);
                for (int i = 0; i < evictNpu.Count; i++)
                {
                    deviceNpuSbsCache[evictNpu[i]]?.Dispose();
                    deviceNpuSbsCache.Remove(evictNpu[i]);
                }
            }

            if (deviceDepthCache.Count > 0)
            {
                var evictDev = new List<int>();
                foreach (var kv in deviceDepthCache)
                    if (!ComicStereoRules.ShouldRetainCachedPage(kv.Key, page, Spread))
                        evictDev.Add(kv.Key);
                for (int i = 0; i < evictDev.Count; i++)
                {
                    ReleaseCachedDepth(deviceDepthCache[evictDev[i]]);
                    deviceDepthCache.Remove(evictDev[i]);
                }
            }
        }

        void RefreshLiveDeviceSettingsIfNeeded(Texture2D mono0, Texture2D mono1, bool pair)
        {
            OnDeviceDepthController.ReadEffectiveSettings(
                out float strength, out float convergence, out float contrast,
                out _, out bool smoothing, out bool edgeBlend);

            if (activeDeviceUsedPicoNpu)
            {
                if (Mathf.Abs(strength - bakedStrength) >= 0.002f)
                {
                    bakedStrength = strength;
                    ClearDeviceNpuCache();
                    CancelDeviceNpuInflight();
                    InvalidatePresentedStereo();
                    return;
                }
                if (Mathf.Abs(convergence - bakedConvergence) >= 0.0005f)
                {
                    bakedConvergence = convergence;
                    if (!TryGetValidNpuSbs(page, out var sbs0)) return;
                    Texture2D sbs1 = null;
                    if (pair && !TryGetValidNpuSbs(page + 1, out sbs1)) return;
                    BakeAndPresentPcSbs(sbs0, sbs1, mono0, mono1, pair, ComputeNpuConvergenceShift(convergence), NpuSharpenStrength);
                }
                return;
            }

            bool condChanged = smoothing != bakedSmoothing || edgeBlend != bakedEdgeBlend;
            bool warpChanged = Mathf.Abs(strength - bakedStrength) >= 0.0001f ||
                               Mathf.Abs(convergence - bakedConvergence) >= 0.0005f ||
                               Mathf.Abs(contrast - bakedContrast) >= 0.002f;
            if (!warpChanged && !condChanged) return;

            if (comicDepth) comicDepth.SyncFromEffectiveSettings();
            if (condChanged)
            {
                ClearDeviceDepthCache();
                InvalidatePresentedStereo();
                return;
            }
            if (!TryGetValidCachedDepth(page, out var depth0)) return;
            RenderTexture depth1 = null;
            if (pair && !TryGetValidCachedDepth(page + 1, out depth1)) return;
            BakeAndPresentOnDevice(mono0, mono1, depth0, depth1, pair);
        }

        // ------------------------------------------------------------------
        // Unified Full-SBS Stereo OVROverlay Display Base
        // ------------------------------------------------------------------

        bool EnsureStereoDisplay(int sbsWidth, int sbsHeight)
        {
#if ABPLAYER_PICO
            bakedFlipY = PicoUiOrientation.FlipY;
#endif
            if (!stereoBakeMat)
            {
                var sh = Resources.Load<Shader>("Shaders/ABPlayerComicStereo");
                if (!sh || !sh.isSupported) return false;
                stereoBakeMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (!stereoQuadMat)
            {
                var sh = Resources.Load<Shader>("Shaders/ABPlayerComicStereoQuad");
                if (!sh || !sh.isSupported) return false;
                stereoQuadMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (!stereoQuadMesh)
            {
                stereoQuadMesh = new Mesh
                {
                    name = "Comic Stereo Quad",
                    hideFlags = HideFlags.HideAndDontSave,
                    vertices = new[] { new Vector3(-.5f, -.5f, 0f), new Vector3(-.5f, .5f, 0f), new Vector3(.5f, .5f, 0f), new Vector3(.5f, -.5f, 0f) },
                    uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right },
                    triangles = new[] { 0, 1, 2, 0, 2, 3 }
                };
                stereoQuadMesh.RecalculateBounds();
            }

            if (!stereoSbsRt || stereoSbsRt.width != sbsWidth || stereoSbsRt.height != sbsHeight || !stereoSbsRt.IsCreated())
            {
                if (stereoSbsRt)
                {
                    if (RenderTexture.active == stereoSbsRt) RenderTexture.active = null;
                    stereoSbsRt.Release();
                    Destroy(stereoSbsRt);
                }
                stereoSbsRt = new RenderTexture(sbsWidth, sbsHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                {
                    name = "Comic Full-SBS Stereo RT",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    useMipMap = false,
                    autoGenerateMips = false,
                    hideFlags = HideFlags.HideAndDontSave
                };
                if (!stereoSbsRt.Create())
                {
                    Destroy(stereoSbsRt);
                    stereoSbsRt = null;
                    return false;
                }
            }

            if (!stereoSurfaceRoot)
            {
                stereoSurfaceRoot = new GameObject("Comic Stereo Surface");
                stereoSurfaceRoot.transform.SetParent(comicHost.Root, false);
                stereoSurfaceRoot.transform.localPosition = Vector3.zero;
                stereoSurfaceRoot.transform.localRotation = Quaternion.identity;
                stereoSurfaceRoot.transform.localScale = Vector3.one;

                // Companion eye-buffer quad (Quest Underlay alpha cutout / Editor Full-SBS display).
                var quadGo = new GameObject("Comic Stereo Quad");
                quadGo.layer = 5; // UI mask layer matching SharedOVROverlayCanvas
                quadGo.transform.SetParent(stereoSurfaceRoot.transform, false);
                quadGo.AddComponent<MeshFilter>().sharedMesh = stereoQuadMesh;
                stereoQuadRenderer = quadGo.AddComponent<MeshRenderer>();
                stereoQuadRenderer.shadowCastingMode = ShadowCastingMode.Off;
                stereoQuadRenderer.receiveShadows = false;
                stereoQuadRenderer.sharedMaterial = stereoQuadMat;
                stereoQuadRenderer.enabled = false;

                // Unified Stereo OVROverlay (Full-SBS direct compositor output).
                var overlayGo = new GameObject("Comic Stereo OVROverlay");
                overlayGo.SetActive(false);
                overlayGo.transform.SetParent(stereoSurfaceRoot.transform, false);
                stereoOverlay = overlayGo.AddComponent<OVROverlay>();
                stereoOverlay.enabled = false;
                stereoOverlay.hidden = true;
                stereoOverlay.currentOverlayShape = OVROverlay.OverlayShape.Quad;
#if ABPLAYER_PICO
                stereoOverlay.currentOverlayType = OVROverlay.UiPlacement(OVROverlay.OverlayType.Underlay);
                stereoOverlay.autoPresent = true;
                stereoOverlay.useQualitySharpening = true;
                stereoOverlay.useExpensiveSuperSample = false;
#else
                stereoOverlay.currentOverlayType = OVROverlay.OverlayType.Underlay;
                stereoOverlay.noDepthBufferTesting = true;
                stereoOverlay.isDynamic = true;
                stereoOverlay.useAutomaticFiltering = true;
                stereoOverlay.useExpensiveSuperSample = false;
                stereoOverlay.invertTextureRects = false;
#endif
                stereoOverlay.compositionDepth = StereoOverlayCompositionDepth;
                stereoOverlay.isAlphaPremultiplied = true;
                stereoOverlay.overrideTextureRectMatrix = true;
                stereoOverlay.SetSrcDestRects(
                    new Rect(0f, 0f, 0.5f, 1f),
                    new Rect(0.5f, 0f, 0.5f, 1f),
                    new Rect(0f, 0f, 1f, 1f),
                    new Rect(0f, 0f, 1f, 1f));
                stereoOverlay.textures[0] = stereoSbsRt;
                stereoOverlay.textures[1] = null;
                overlayGo.SetActive(true);
            }

            stereoOverlay.textures[0] = stereoSbsRt;
            stereoOverlay.textures[1] = null;
            stereoQuadMat.mainTexture = stereoSbsRt;
            return true;
        }

        bool BakeAndPresentPcSbs(Texture2D sbs0, Texture2D sbs1, Texture2D mono0, Texture2D mono1, bool pair, float convergenceShift = 0f, float sharpenStrength = 0f)
        {
            if (!sbs0) return false;
            // Use the synthesized Full-SBS eye dimensions directly so the baked RT matches
            // sbs0/sbs1 1:1 (preserving upscaled NPU/PC crispness without odd-height downsampling).
            int w0 = sbs0.width > 1 ? sbs0.width / 2 : (mono0 ? mono0.width : 0);
            int h0 = sbs0.height > 0 ? sbs0.height : (mono0 ? mono0.height : 0);
            int w1 = pair && sbs1 ? (sbs1.width > 1 ? sbs1.width / 2 : (mono1 ? mono1.width : 0)) : 0;
            int h1 = pair && sbs1 ? (sbs1.height > 0 ? sbs1.height : (mono1 ? mono1.height : 0)) : 0;

            var layout = ComicStereoRules.ComputeStereoSurfaceLayout(
                w0, h0, w1, h1, pair && sbs1 != null, Rtl, ComicSlotWidth, ComicViewportH, SystemInfo.maxTextureSize);
            if (!EnsureStereoDisplay(layout.SbsWidth, layout.SbsHeight)) return false;

            var prevActive = RenderTexture.active;
            try
            {
                RenderTexture.active = stereoSbsRt;
                GL.Clear(false, true, Color.clear);
                stereoBakeMat.SetFloat(PropStereoConvergenceShift, convergenceShift);
                stereoBakeMat.SetFloat(PropStereoSharpness, sharpenStrength);

                for (int eye = 0; eye < 2; eye++)
                {
                    float eyeX = eye * 0.5f;
                    stereoBakeMat.SetFloat(PropStereoEyeOverride, eye);

                    BlitSubRect(sbs0, layout.Page0, eyeX, BakePassPcSbs);
                    if (layout.PageCount == 2 && sbs1)
                        BlitSubRect(sbs1, layout.Page1, eyeX, BakePassPcSbs);
                    if (layout.HasSeam)
                        BlitSpineSeam(layout, eyeX);
                }
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            ApplyPresentedStereoLayout(layout);
            return true;
        }

        bool BakeAndPresentOnDevice(Texture2D mono0, Texture2D mono1, Texture depth0, Texture depth1, bool pair)
        {
            if (!mono0 || !depth0) return false;
            int w1 = pair && mono1 && depth1 ? mono1.width : 0;
            int h1 = pair && mono1 && depth1 ? mono1.height : 0;

            var layout = ComicStereoRules.ComputeStereoSurfaceLayout(
                mono0.width, mono0.height, w1, h1, pair && mono1 && depth1, Rtl, ComicSlotWidth, ComicViewportH, SystemInfo.maxTextureSize);
            if (!EnsureStereoDisplay(layout.SbsWidth, layout.SbsHeight)) return false;

            OnDeviceDepthController.ReadEffectiveSettings(
                out float strength, out float convergence, out float contrast,
                out _, out bool smoothing, out bool edgeBlend);
            bakedStrength = strength;
            bakedConvergence = convergence;
            bakedContrast = contrast;
            bakedSmoothing = smoothing;
            bakedEdgeBlend = edgeBlend;

            var prevActive = RenderTexture.active;
            try
            {
                RenderTexture.active = stereoSbsRt;
                GL.Clear(false, true, Color.clear);

                stereoBakeMat.SetFloat(PropOnDevice3D, 1f);
                stereoBakeMat.SetFloat(PropDepthStrength, strength);
                stereoBakeMat.SetFloat(PropDepthConvergence, convergence);
                stereoBakeMat.SetFloat(PropDepthContrast, contrast);
                stereoBakeMat.SetFloat(PropDepthMix, 1f);

                for (int eye = 0; eye < 2; eye++)
                {
                    float eyeX = eye * 0.5f;
                    stereoBakeMat.SetFloat(PropStereoEyeOverride, eye);

                    stereoBakeMat.SetTexture(PropDepthTex, depth0);
                    BlitSubRect(mono0, layout.Page0, eyeX, BakePassOnDevice);

                    if (layout.PageCount == 2 && mono1 && depth1)
                    {
                        stereoBakeMat.SetTexture(PropDepthTex, depth1);
                        BlitSubRect(mono1, layout.Page1, eyeX, BakePassOnDevice);
                    }
                    if (layout.HasSeam)
                        BlitSpineSeam(layout, eyeX);
                }
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            ApplyPresentedStereoLayout(layout);
            return true;
        }

        void BlitSubRect(Texture src, in ComicStereoPageSlot slot, float eyeOffsetX, int pass)
        {
            var dest = new Vector4(
                eyeOffsetX + slot.NormX * 0.5f,
                slot.NormY,
                slot.NormW * 0.5f,
                slot.NormH);
#if ABPLAYER_PICO
            if (bakedFlipY) dest = PicoUiOrientation.ReflectDestinationY(dest);
#endif
            stereoBakeMat.SetVector(PropDestRect, dest);
            Graphics.Blit(src, stereoSbsRt, stereoBakeMat, pass);
        }

        void BlitSpineSeam(in ComicStereoSurfaceLayout layout, float eyeOffsetX)
        {
            float seamW = Mathf.Max(2f / Mathf.Max(1, layout.EyeWidth), 3f / Mathf.Max(1f, layout.TotalW));
            float x = eyeOffsetX + Mathf.Clamp01(layout.SeamNormX - seamW * 0.5f) * 0.5f;
            stereoBakeMat.SetColor(PropFillColor, SpineShadowColor);
            stereoBakeMat.SetVector(PropDestRect, new Vector4(x, 0f, seamW * 0.5f, 1f));
            Graphics.Blit(Texture2D.whiteTexture, stereoSbsRt, stereoBakeMat, BakePassSolidColor);
        }

        void ApplyPresentedStereoLayout(in ComicStereoSurfaceLayout layout)
        {
            activeStereoLayout = layout;
            var localPos = new Vector3(layout.CenterX * 0.001f, layout.CenterY * 0.001f, 0.0005f);
            var localScale = new Vector3(layout.TotalW * 0.001f, layout.TotalH * 0.001f, 1f);

            if (stereoOverlay)
            {
                stereoOverlay.transform.localPosition = localPos;
                stereoOverlay.transform.localRotation = Quaternion.identity;
                stereoOverlay.transform.localScale = localScale;
                stereoOverlay.textures[0] = stereoSbsRt;
                stereoOverlay.textures[1] = null;
            }
            if (stereoQuadRenderer)
            {
                stereoQuadRenderer.transform.localPosition = localPos;
                stereoQuadRenderer.transform.localRotation = Quaternion.identity;
#if ABPLAYER_PICO
                // The fallback mesh samples the same SBS texture outside the compositor.
                if (bakedFlipY) localScale.y = -localScale.y;
#endif
                stereoQuadRenderer.transform.localScale = localScale;
            }

            // Hide mono 2D page images while Stereo OVROverlay owns the display (keeps HitCollider & HintPill intact).
            for (int i = 0; i < printed.Length; i++)
                if (printed[i]) printed[i].enabled = false;
            if (centerSeamRect) centerSeamRect.gameObject.SetActive(false);

            stereoReady = true;
            UpdateStereoDisplayRuntimeState();
        }

        void SyncStereoSurfacePose()
        {
            if (!stereoReady) return;
            UpdateStereoDisplayRuntimeState();
        }

        void UpdateStereoDisplayRuntimeState()
        {
            if (!stereoReady || !stereoSbsRt)
            {
                HideStereoDisplay();
                return;
            }

            bool xrActive = SharedOVROverlayCanvas.XrActive;
            bool inFront = IsStereoViewerInFront();
            bool useCompositorOverlay = xrActive && inFront && stereoOverlay != null;

            if (stereoOverlay)
            {
#if ABPLAYER_PICO
                stereoOverlay.currentOverlayType = OVROverlay.UiPlacement(OVROverlay.OverlayType.Underlay);
#else
                stereoOverlay.currentOverlayType = OVROverlay.OverlayType.Underlay;
                stereoOverlay.noDepthBufferTesting = true;
#endif
                stereoOverlay.compositionDepth = StereoOverlayCompositionDepth;
                stereoOverlay.hidden = !useCompositorOverlay;
                if (useCompositorOverlay && !stereoOverlay.enabled) stereoOverlay.enabled = true;
                else if (!useCompositorOverlay && stereoOverlay.enabled) stereoOverlay.enabled = false;
            }

            if (stereoQuadRenderer && stereoQuadMat)
            {
                bool submitted = useCompositorOverlay && stereoOverlay.isOverlayVisible;
#if ABPLAYER_PICO
                // On PICO, stereoOverlay submits as an Overlay behind UI (order 16 vs comicHost 15),
                // so hide the eye-buffer quad once the hardware stereo compositor layer is live.
                if (submitted)
                {
                    stereoQuadRenderer.enabled = false;
                }
                else
                {
                    var zTest = VirtualEnvironmentManager.ProtectUIFromScenery || VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible
                        ? CompareFunction.Always
                        : CompareFunction.LessEqual;
                    stereoQuadMat.mainTexture = stereoSbsRt;
                    stereoQuadMat.SetInt(PropShowTexture, 1);
                    stereoQuadMat.SetFloat(PropScreenZTest, (float)zTest);
                    stereoQuadRenderer.enabled = true;
                }
#else
                var zTest = VirtualEnvironmentManager.ProtectUIFromScenery || VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible
                    ? CompareFunction.Always
                    : CompareFunction.LessEqual;
                stereoQuadMat.mainTexture = stereoSbsRt;
                stereoQuadMat.SetInt(PropShowTexture, submitted ? 0 : 1);
                stereoQuadMat.SetFloat(PropScreenZTest, (float)zTest);
                stereoQuadRenderer.enabled = true;
#endif
            }
        }

        bool IsStereoViewerInFront()
        {
            if (!stereoOverlay) return true;
            var cam = OVRManager.FindMainCamera();
            if (!cam) return true;
            return Vector3.Dot(cam.transform.position - stereoOverlay.transform.position, stereoOverlay.transform.forward) <= -0.04f;
        }

        void HideStereoDisplay()
        {
            if (stereoOverlay)
            {
                stereoOverlay.hidden = true;
                stereoOverlay.enabled = false;
            }
            if (stereoQuadRenderer) stereoQuadRenderer.enabled = false;
        }

        void ReleaseStereoDisplay()
        {
            HideStereoDisplay();
            if (stereoOverlay)
            {
                stereoOverlay.textures[0] = null;
                stereoOverlay.textures[1] = null;
            }
            if (stereoSurfaceRoot)
            {
                Destroy(stereoSurfaceRoot);
                stereoSurfaceRoot = null;
            }
            stereoOverlay = null;
            stereoQuadRenderer = null;
            if (stereoSbsRt)
            {
                if (RenderTexture.active == stereoSbsRt) RenderTexture.active = null;
                stereoSbsRt.Release();
                Destroy(stereoSbsRt);
                stereoSbsRt = null;
            }
            if (stereoBakeMat) { Destroy(stereoBakeMat); stereoBakeMat = null; }
            if (stereoQuadMat) { Destroy(stereoQuadMat); stereoQuadMat = null; }
            if (stereoQuadMesh) { Destroy(stereoQuadMesh); stereoQuadMesh = null; }
        }
    }
}
