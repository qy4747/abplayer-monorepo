using System;
using System.Collections.Generic;
using System.Globalization;

namespace ABPlayer
{
    public enum ComicStereoSourcePreference
    {
        PcFirst = 0,
        DeviceOnly = 1,
    }

    public enum ComicStereoRoute
    {
        None = 0,
        PcSbs = 1,
        OnDevice = 2,
    }

    public readonly struct ComicStereoRouteDecision
    {
        public readonly ComicStereoRoute Route;
        public readonly bool IsAutoFallback;

        public ComicStereoRouteDecision(ComicStereoRoute route, bool isAutoFallback)
        {
            Route = route;
            IsAutoFallback = isAutoFallback;
        }
    }

    public readonly struct ComicStereoPageSlot
    {
        public readonly float CanvasX;
        public readonly float CanvasY;
        public readonly float CanvasW;
        public readonly float CanvasH;
        // Normalized [0..1] placement inside a single eye half of the Full-SBS surface.
        public readonly float NormX;
        public readonly float NormY;
        public readonly float NormW;
        public readonly float NormH;

        public ComicStereoPageSlot(
            float canvasX, float canvasY, float canvasW, float canvasH,
            float normX, float normY, float normW, float normH)
        {
            CanvasX = canvasX;
            CanvasY = canvasY;
            CanvasW = canvasW;
            CanvasH = canvasH;
            NormX = normX;
            NormY = normY;
            NormW = normW;
            NormH = normH;
        }
    }

    public readonly struct ComicStereoSurfaceLayout
    {
        public readonly float CenterX;
        public readonly float CenterY;
        public readonly float TotalW;
        public readonly float TotalH;
        public readonly int EyeWidth;
        public readonly int EyeHeight;
        public readonly int SbsWidth;
        public readonly int SbsHeight;
        public readonly int PageCount;
        public readonly ComicStereoPageSlot Page0;
        public readonly ComicStereoPageSlot Page1;
        public readonly bool HasSeam;
        public readonly float SeamNormX;

        public ComicStereoSurfaceLayout(
            float centerX, float centerY, float totalW, float totalH,
            int eyeWidth, int eyeHeight, int pageCount,
            ComicStereoPageSlot page0, ComicStereoPageSlot page1,
            bool hasSeam, float seamNormX)
        {
            CenterX = centerX;
            CenterY = centerY;
            TotalW = totalW;
            TotalH = totalH;
            EyeWidth = eyeWidth;
            EyeHeight = eyeHeight;
            SbsWidth = eyeWidth * 2;
            SbsHeight = eyeHeight;
            PageCount = pageCount;
            Page0 = page0;
            Page1 = page1;
            HasSeam = hasSeam;
            SeamNormX = seamNormX;
        }
    }

    /// <summary>
    /// Pure decision, routing, prefetch, and Full-SBS surface layout rules for dual-route Comic 3D
    /// (Route 1: PC spatial-3d-server Full-SBS; Route 2: On-device static DA-V2 Small INT8).
    /// </summary>
    public static class ComicStereoRules
    {
        public const int PcMaxEdge = 2048;
        public const int MaxSingleEyeEdge = 2048;
        public const int MaxSpreadEyeWidth = 2880;
        public const int MaxSpreadEyeHeight = 2048;
        public const int MinEyeEdge = 64;
        public const int PicoNpuMinDim = 100;
        public const int PicoNpuMaxDim = 2048;
        public const int PicoNpuUpscaleTriggerMaxEdge = 1600;
        public const float SpreadHalfGap = 2f;

        /// <summary>
        /// Computes even B3110 Mono2Stereo photo input dimensions. Low-resolution comic pages
        /// (&lt; 1600px max edge) are upscaled up to 2x (capped at 2048px) so Mono2Stereo's 3D
        /// perspective depth-mesh rasterizer does not smear thin manga text strokes at 1x resolution.
        /// High-resolution pages (&gt;= 1600px) stay 1:1 (only padding +1px if odd) or scale down to 2048px.
        /// </summary>
        public static bool ComputePicoMono2StereoInputSize(int srcWidth, int srcHeight, out int outWidth, out int outHeight)
        {
            outWidth = 0;
            outHeight = 0;
            if (srcWidth <= 0 || srcHeight <= 0) return false;
            int maxSide = Math.Max(srcWidth, srcHeight);
            float scale = 1f;
            if (maxSide > PicoNpuMaxDim)
            {
                scale = (float)PicoNpuMaxDim / maxSide;
            }
            else if (maxSide < PicoNpuUpscaleTriggerMaxEdge)
            {
                scale = Math.Min(2f, (float)PicoNpuMaxDim / maxSide);
            }
            int w = (int)Math.Round(srcWidth * scale);
            int h = (int)Math.Round(srcHeight * scale);
            int minSide = Math.Min(w, h);
            if (minSide < PicoNpuMinDim && minSide > 0)
            {
                float up = (float)PicoNpuMinDim / minSide;
                w = (int)Math.Round(w * up);
                h = (int)Math.Round(h * up);
            }
            outWidth = MakeEvenUp(ClampEdge(w, PicoNpuMinDim, PicoNpuMaxDim), PicoNpuMaxDim);
            outHeight = MakeEvenUp(ClampEdge(h, PicoNpuMinDim, PicoNpuMaxDim), PicoNpuMaxDim);
            return outWidth >= PicoNpuMinDim && outHeight >= PicoNpuMinDim;
        }

        /// <summary>
        /// Resolves which 3D route should service the current comic page/spread.
        /// Default PcFirst prefers Route 1 whenever PC spatial service is ready and auto-falls back
        /// to Route 2 (on-device) when offline or when PC synthesis fails.
        /// </summary>
        public static ComicStereoRouteDecision ResolveRoute(
            ComicStereoSourcePreference preference,
            bool pcAvailable,
            bool pcFailedForPage,
            bool deviceAvailable,
            bool deviceFailedForPage)
        {
            if (preference == ComicStereoSourcePreference.PcFirst)
            {
                if (pcAvailable && !pcFailedForPage)
                    return new ComicStereoRouteDecision(ComicStereoRoute.PcSbs, isAutoFallback: false);
                if (deviceAvailable && !deviceFailedForPage)
                    return new ComicStereoRouteDecision(ComicStereoRoute.OnDevice, isAutoFallback: true);
                return new ComicStereoRouteDecision(ComicStereoRoute.None, isAutoFallback: false);
            }

            if (deviceAvailable && !deviceFailedForPage)
                return new ComicStereoRouteDecision(ComicStereoRoute.OnDevice, isAutoFallback: false);
            return new ComicStereoRouteDecision(ComicStereoRoute.None, isAutoFallback: false);
        }

        /// <summary>
        /// When a comic page originates from AVM PC photo folders (/api/quest/photos/{id}?library=...),
        /// rewrite straight to spatial-3d-server's /api/spatial/photos/{id} endpoint so the headset
        /// never re-uploads bytes back to the PC. All other sources (external plugins, cloud drives,
        /// local folders, CBZ/ZIP entries) return false and use POST /api/spatial/photos/render.
        /// </summary>
        public static bool TryBuildAvmSpatialPhotoPath(string sourceUrl, string archiveEntry, int maxEdge, out string spatialPath)
        {
            spatialPath = "";
            if (!string.IsNullOrEmpty(archiveEntry) || string.IsNullOrWhiteSpace(sourceUrl))
                return false;
            if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
                return false;
            const string marker = "/api/quest/photos/";
            string path = uri.AbsolutePath ?? "";
            if (!path.StartsWith(marker, StringComparison.Ordinal))
                return false;
            string idPart = path.Substring(marker.Length);
            if (idPart.Length == 0 || !int.TryParse(idPart, NumberStyles.None, CultureInfo.InvariantCulture, out int photoId) || photoId <= 0)
                return false;
            string query = uri.Query ?? "";
            if (query.IndexOf("library=", StringComparison.Ordinal) < 0)
                return false;
            int clampedEdge = ClampEdge(maxEdge, 64, 4096);
            string sep = query.Length > 1 ? "&" : "?";
            spatialPath = "/api/spatial/photos/" + photoId.ToString(CultureInfo.InvariantCulture) + query + sep + "max_edge=" + clampedEdge.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        public static string BuildUploadSpatialPhotoPath(int maxEdge)
        {
            int clampedEdge = ClampEdge(maxEdge, 64, 4096);
            return "/api/spatial/photos/render?max_edge=" + clampedEdge.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Returns true when a comic upload request (/api/spatial/photos/render) receives a route-missing
        /// status from an older desktop server (e.g. 1.2.7). AVM GET /api/spatial/photos/{id} 404s remain
        /// per-photo errors because that endpoint already existed in 1.2.7.
        /// </summary>
        public static bool IsUnsupportedUploadEndpointStatus(bool useAvmGet, long statusCode) =>
            !useAvmGet && (statusCode == 404 || statusCode == 405 || statusCode == 501);

        /// <summary>
        /// Returns true when /api/spatial/health succeeded for an online server that did not advertise
        /// photo_upload_render (e.g. desktop 1.2.7), so comic uploads can fall back to on-device immediately.
        /// </summary>
        public static bool IsLegacyDesktopForComicUpload(bool canUseRtx3D, bool spatialHealthKnown, bool photoUploadRenderSupported) =>
            canUseRtx3D && spatialHealthKnown && !photoUploadRenderSupported;

        /// <summary>
        /// Validates a Full-SBS texture returned by PC spatial-3d-server against the mono page aspect.
        /// </summary>
        public static bool IsValidFullSbsDimensions(int sbsWidth, int sbsHeight, int monoWidth, int monoHeight)
        {
            if (sbsWidth < 128 || sbsHeight < 64 || (sbsWidth & 1) != 0)
                return false;
            if (monoWidth <= 0 || monoHeight <= 0)
                return true;
            float sbsEyeAspect = (float)(sbsWidth / 2) / sbsHeight;
            float monoAspect = (float)monoWidth / monoHeight;
            return Math.Abs(sbsEyeAspect - monoAspect) <= Math.Max(0.04f, monoAspect * 0.04f);
        }

        /// <summary>
        /// Returns page indices to prefetch after the current visible page(s) are displayed,
        /// ordered strictly by reading direction so next-page flips hit warm stereo cache at 0 ms.
        /// </summary>
        public static int[] ResolvePrefetchIndices(int currentPage, int totalPages, bool spread, int stepDirection)
        {
            if (totalPages <= 0 || currentPage < 0 || currentPage >= totalPages)
                return Array.Empty<int>();
            int stride = spread ? 2 : 1;
            int dir = stepDirection < 0 ? -1 : 1;
            var list = new List<int>(stride * 2);

            void AddSpread(int anchor)
            {
                if (anchor < 0 || anchor >= totalPages) return;
                for (int i = 0; i < stride; i++)
                {
                    int idx = anchor + i;
                    if (idx >= 0 && idx < totalPages && !IsVisiblePage(idx, currentPage, spread) && !list.Contains(idx))
                        list.Add(idx);
                }
            }

            AddSpread(currentPage + dir * stride);
            if (dir > 0)
                AddSpread(currentPage - stride);
            else
                AddSpread(currentPage + stride);

            return list.ToArray();
        }

        public static bool IsVisiblePage(int index, int currentPage, bool spread) =>
            index == currentPage || (spread && index == currentPage + 1);

        /// <summary>
        /// Cache retention window: keeps previous spread, current spread, and next spread warm
        /// while bounding GPU memory strictly.
        /// </summary>
        public static bool ShouldRetainCachedPage(int cachedIndex, int currentPage, bool spread)
        {
            int stride = spread ? 2 : 1;
            int minKeep = currentPage - stride;
            int maxKeep = currentPage + stride * 2 - 1;
            return cachedIndex >= minKeep && cachedIndex <= maxKeep;
        }

        /// <summary>
        /// Computes exact canvas union bounds, per-page normalized eye sub-rects, and Full-SBS
        /// RenderTexture dimensions so 3D Stereo OVROverlay matches 2D page placement sub-pixel-for-pixel.
        /// </summary>
        public static ComicStereoSurfaceLayout ComputeStereoSurfaceLayout(
            int w0, int h0,
            int w1, int h1,
            bool spread,
            bool rtl,
            float slotWidth,
            float viewportHeight,
            int maxTextureSize)
        {
            bool hasSecond = spread && w1 > 0 && h1 > 0;
            Fit(w0, h0, slotWidth, viewportHeight, out float fw0, out float fh0);
            float cx0 = spread ? (!rtl ? -fw0 * 0.5f - SpreadHalfGap : fw0 * 0.5f + SpreadHalfGap) : 0f;
            float minX = cx0 - fw0 * 0.5f;
            float maxX = cx0 + fw0 * 0.5f;
            float minY = -fh0 * 0.5f;
            float maxY = fh0 * 0.5f;

            float fw1 = 0f, fh1 = 0f, cx1 = 0f;
            if (hasSecond)
            {
                Fit(w1, h1, slotWidth, viewportHeight, out fw1, out fh1);
                cx1 = rtl ? -fw1 * 0.5f - SpreadHalfGap : fw1 * 0.5f + SpreadHalfGap;
                minX = Math.Min(minX, cx1 - fw1 * 0.5f);
                maxX = Math.Max(maxX, cx1 + fw1 * 0.5f);
                minY = Math.Min(minY, -fh1 * 0.5f);
                maxY = Math.Max(maxY, fh1 * 0.5f);
            }

            float totalW = Math.Max(1f, maxX - minX);
            float totalH = Math.Max(1f, maxY - minY);
            float centerX = 0.5f * (minX + maxX);
            float centerY = 0.5f * (minY + maxY);

            int maxTex = Math.Max(256, maxTextureSize);
            int maxEyeW = Math.Min(hasSecond ? MaxSpreadEyeWidth : MaxSingleEyeEdge, maxTex / 2);
            int maxEyeH = Math.Min(hasSecond ? MaxSpreadEyeHeight : MaxSingleEyeEdge, maxTex);

            // Preserve source pixel sharpness without upscaling beyond source pixels.
            // For spreads, include the proportional center-gap pixels so the gap never forces
            // targetH to shrink below nativeEyeH (which would trigger full-page vertical blur).
            int nativeEyeH = hasSecond ? Math.Max(h0, h1) : Math.Max(h0, 1);
            int nativeGapPx = hasSecond
                ? (int)Math.Ceiling((2f * SpreadHalfGap / totalH) * nativeEyeH)
                : 0;
            int nativeEyeW = hasSecond
                ? Math.Max(w0, 1) + Math.Max(w1, 1) + nativeGapPx
                : Math.Max(w0, 1);
            float aspect = totalW / totalH;

            int targetH = Math.Min(maxEyeH, Math.Max(MinEyeEdge, nativeEyeH));
            int targetW = (int)Math.Round(targetH * aspect);
            if (targetW > maxEyeW)
            {
                targetW = maxEyeW;
                targetH = (int)Math.Round(targetW / aspect);
            }
            if (targetW > nativeEyeW && nativeEyeW >= MinEyeEdge)
            {
                // Avoid unnecessary upsampling on small images while honoring aspect ratio.
                float down = (float)nativeEyeW / targetW;
                targetW = nativeEyeW;
                targetH = Math.Max(MinEyeEdge, (int)Math.Round(targetH * down));
            }

            targetW = MakeEvenUp(ClampEdge(targetW, MinEyeEdge, maxEyeW), maxEyeW);
            targetH = MakeEvenUp(ClampEdge(targetH, MinEyeEdge, maxEyeH), maxEyeH);

            var slot0 = MakeSlot(cx0, 0f, fw0, fh0, minX, minY, totalW, totalH);
            var slot1 = hasSecond
                ? MakeSlot(cx1, 0f, fw1, fh1, minX, minY, totalW, totalH)
                : default;

            float seamNormX = hasSecond ? Clamp01((0f - minX) / totalW) : 0.5f;
            return new ComicStereoSurfaceLayout(
                centerX, centerY, totalW, totalH,
                targetW, targetH,
                hasSecond ? 2 : 1,
                slot0, slot1,
                hasSecond, seamNormX);
        }

        public static string FormatToggleLabel(bool stereoEnabled, bool stereoReady, ComicStereoRoute activeRoute)
        {
            if (!stereoEnabled) return "漫画 3D";
            if (!stereoReady) return "3D 准备中";
            return activeRoute == ComicStereoRoute.PcSbs ? "PC 3D" : "端侧 3D";
        }

        public static string FormatSourceButtonLabel(
            ComicStereoSourcePreference preference,
            ComicStereoRoute activeRoute,
            bool isAutoFallback)
        {
            if (preference == ComicStereoSourcePreference.DeviceOnly)
                return "来源·端侧";
            if (isAutoFallback || activeRoute == ComicStereoRoute.OnDevice)
                return "自动·端侧";
            return "来源·PC";
        }

        static ComicStereoPageSlot MakeSlot(
            float cx, float cy, float w, float h,
            float minX, float minY, float totalW, float totalH)
        {
            float nx = Clamp01((cx - w * 0.5f - minX) / totalW);
            float ny = Clamp01((cy - h * 0.5f - minY) / totalH);
            float nw = Clamp01(w / totalW);
            float nh = Clamp01(h / totalH);
            return new ComicStereoPageSlot(cx, cy, w, h, nx, ny, nw, nh);
        }

        static void Fit(int texW, int texH, float maxW, float maxH, out float outW, out float outH)
        {
            float w = Math.Max(1, texW);
            float h = Math.Max(1, texH);
            float scale = Math.Min(maxW / w, maxH / h);
            outW = w * scale;
            outH = h * scale;
        }

        static int ClampEdge(int value, int min, int max) =>
            value < min ? min : (value > max ? max : value);

        static int MakeEvenUp(int value, int maxEven)
        {
            int cap = maxEven & ~1;
            int even = (value + 1) & ~1;
            if (even > cap) even = cap;
            return even < 2 ? 2 : even;
        }

        static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
    }
}
