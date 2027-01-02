using System;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    /// <summary>
    /// Unified stereo / VR playback format aligned to ABPlayer's Projection (Flat / VR180 / VR360),
    /// StereoLayout (Mono / SBS / TB), and StereoPacking (Auto / Half / Full) runtime model.
    /// </summary>
    public enum DetectedStereoFormat
    {
        Flat2D = 0,
        FlatSbsHalf = 1,
        FlatSbsFull = 2,
        FlatTbHalf = 3,
        FlatTbFull = 4,
        Vr180Mono = 5,
        Vr180Sbs = 6,
        Vr180Tb = 7,
        Vr360Mono = 8,
        Vr360Sbs = 9,
        Vr360Tb = 10,
        FlatSbsAuto = 11,
        FlatTbAuto = 12
    }

    public enum StereoDetectSignalSource
    {
        Default = 0,
        Filename = 1,
        AspectRatio = 2,
        FrameProbe = 3,
        Manual = 4
    }

    public sealed class StereoAutoDetectOptions
    {
        public bool EnableFilenameDetection = true;
        public bool EnableAspectRatioHeuristic = false;
        public bool EnableFrameProbe = false;
        public DetectedStereoFormat TwoToOneFallbackFormat = DetectedStereoFormat.Vr180Sbs;

        public static StereoAutoDetectOptions Defaults => new StereoAutoDetectOptions();
    }

    public struct FrameLumaProbeResult
    {
        public int DetectedStereoLayout; // 0 = 2D / inconclusive, 1 = SBS, 2 = TB
        public float Confidence;
        public float SbsScore;
        public float TbScore;
        public float SbsCorrelation;
        public float TbCorrelation;
        public float SbsMad;
        public float TbMad;
        public float MeanLuma;
        public float StdDevLuma;
        public bool IsUniformOrDark;
        public string Reason;

        public bool HasStereoDetection => DetectedStereoLayout == 1 || DetectedStereoLayout == 2;
    }

    public sealed class StereoAutoDetectInput
    {
        public string Filename = "";
        public int VideoWidth;
        public int VideoHeight;
        public bool HasManualOverride;
        public DetectedStereoFormat ManualFormat = DetectedStereoFormat.Flat2D;
        public int ManualPackingCode = -1; // -1 = derive from ManualFormat (0=Auto, 1=Half, 2=Full)
        public bool ManualEyesSwapped;
        public FrameLumaProbeResult? FrameProbe;
    }

    public sealed class StereoAutoDetectResult
    {
        public DetectedStereoFormat Format;
        public int ProjectionCode;     // 0 = Flat, 1 = Equirect180, 2 = Equirect360
        public int StereoLayout;       // 0 = Mono/2D, 1 = SBS, 2 = TB/OU
        public int PackingCode;        // 0 = Auto, 1 = Half, 2 = Full (matches StereoPacking)
        public string ProjectionName = "flat";
        public string StereoModeName = "mono";
        public bool EyesSwapped;
        public StereoDetectSignalSource SignalSource;
        public float Confidence;
        public string Reason = "";

        public bool IsStereo => StereoLayout != 0;
        public bool IsVr => ProjectionCode != 0;
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) Stereo & VR Format Auto-Detection rule engine.
    /// Signals (independently toggleable):
    ///   1. Filename / tag token matching (default ON)
    ///   2. Optional downsampled frame luma similarity probe (default OFF)
    ///   3. Conservative aspect-ratio heuristic (default OFF)
    /// Priority: Manual override > Filename match > Frame probe > Aspect ratio > Default Flat2D.
    /// </summary>
    public static class StereoAutoDetectRules
    {
        const RegexOptions RxFlags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // ---- Projection tags (never match bare _180_ / _360_ without explicit VR/stereo/equirect context) ----
        static readonly Regex Vr180ExplicitRe = new Regex(
            @"(?<![a-z0-9])(?:vr[\s_.-]*180|180[\s_.-]*vr|180x180|180_180|fisheye[\s_.-]*(?:180|190|200)|mkx[\s_.-]*(?:200|220)|vrca[\s_.-]*220|rf52|half[\s_.-]*equirect(?:angular)?|hequirect)(?![a-z0-9])" +
            @"|(?<![a-z0-9])(?:vr[\s_.-]*)?180\s*(?:°|度)" +
            @"|(?<![a-z0-9])(?:vr[\s_.-]*)?180[\s_.-]*(?:3d|sbs|hsbs|fsbs|lr|rl|tb|htb|ftb|ou|hou|fou|tab|ab|3dh|3dv|mono|2d|equirect(?:angular)?)(?![a-z0-9])" +
            @"|(?<![a-z0-9])(?:3d|sbs|hsbs|fsbs|lr|rl|tb|htb|ftb|ou|hou|fou|tab|ab|3dh|3dv|mono|2d|equirect(?:angular)?)[\s_.-]*(?:vr[\s_.-]*)?180(?![a-z0-9])",
            RxFlags);

        static readonly Regex Vr360ExplicitRe = new Regex(
            @"(?<![a-z0-9])(?:vr[\s_.-]*360|360[\s_.-]*vr|360x180|(?<!half[\s_.-])equirect(?:angular)?)(?![a-z0-9])" +
            @"|(?<![a-z0-9])(?:vr[\s_.-]*)?360\s*(?:°|度|全景)" +
            @"|(?<![a-z0-9])(?:vr[\s_.-]*)?360[\s_.-]*(?:3d|sbs|hsbs|fsbs|lr|rl|tb|htb|ftb|ou|hou|fou|tab|ab|3dh|3dv|mono|2d|equirect(?:angular)?)(?![a-z0-9])" +
            @"|(?<![a-z0-9])(?:3d|sbs|hsbs|fsbs|lr|rl|tb|htb|ftb|ou|hou|fou|tab|ab|3dh|3dv|mono|2d)[\s_.-]*(?:vr[\s_.-]*)?360(?![a-z0-9])",
            RxFlags);

        // ---- Stereo layout & packing tags (support compound VR180TB / VR360TB / VR180MONO / 180TB / 360SBS tokens) ----
        static readonly Regex HalfSbsRe = new Regex(
            @"(?<![a-z0-9])(?:(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*)?(?:h[\s_.-]?sbs|half[\s_.-]?sbs|sbs[\s_.-]?half|sbs[\s_.-]?h)(?:[\s_.-]*(?:vr[\s_.-]*)?(?:180|360))?(?![a-z0-9])|半宽[\s_.-]*(?:左右|3d)|(?:左右|3d)[\s_.-]*半宽",
            RxFlags);

        // Note: MVC / FS3D are intentionally NOT mapped to Full-SBS because Media3 does not unpack MVC into SBS frames.
        static readonly Regex FullSbsRe = new Regex(
            @"(?<![a-z0-9])(?:(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*)?(?:f[\s_.-]?sbs|full[\s_.-]?sbs|sbs[\s_.-]?full|sbs[\s_.-]?f)(?:[\s_.-]*(?:vr[\s_.-]*)?(?:180|360))?(?![a-z0-9])|全宽[\s_.-]*(?:左右|3d)|(?:左右|3d)[\s_.-]*全宽",
            RxFlags);

        static readonly Regex GenericSbsRe = new Regex(
            @"(?<![a-z0-9])(?:(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*)?(?:sbs|3d[\s_.-]?sbs|3d[\s_.-]?h|side[\s_.-]?by[\s_.-]?side|lr|rl)(?:[\s_.-]*(?:vr[\s_.-]*)?(?:180|360))?(?![a-z0-9])|左右[\s_.-]*3d|3d[\s_.-]*左右",
            RxFlags);

        static readonly Regex SwappedRlRe = new Regex(
            @"(?<![a-z0-9])(?:(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*)?rl(?:[\s_.-]*(?:vr[\s_.-]*)?(?:180|360))?(?![a-z0-9])",
            RxFlags);

        static readonly Regex HalfTbRe = new Regex(
            @"(?<![a-z0-9])(?:(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*)?(?:h[\s_.-]?(?:tb|ou|tab|ab)|half[\s_.-]?(?:tb|ou|tab|ab)|(?:tb|ou|tab|ab)[\s_.-]?half)(?:[\s_.-]*(?:vr[\s_.-]*)?(?:180|360))?(?![a-z0-9])|半高(?!清)[\s_.-]*(?:上下|3d)|(?:上下|3d)[\s_.-]*半高(?!清)",
            RxFlags);

        static readonly Regex FullTbRe = new Regex(
            @"(?<![a-z0-9])(?:(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*)?(?:f[\s_.-]?(?:tb|ou|tab|ab)|full[\s_.-]?(?:tb|ou|tab|ab)|(?:tb|ou|tab|ab)[\s_.-]?full)(?:[\s_.-]*(?:vr[\s_.-]*)?(?:180|360))?(?![a-z0-9])|全高(?!清)[\s_.-]*(?:上下|3d)|(?:上下|3d)[\s_.-]*全高(?!清)",
            RxFlags);

        // Bare "AB" is NOT matched here (avoids AB.Test.1080p.mp4 false positive); contextual AB is matched only with 3D/VR180/VR360.
        static readonly Regex GenericTbRe = new Regex(
            @"(?<![a-z0-9])(?:(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*)?(?:tb|ou|tab|3d[\s_.-]?(?:tb|ou|ab|v)|over[\s_.-]?under|top[\s_.-]?(?:and[\s_.-]?)?bottom)(?:[\s_.-]*(?:vr[\s_.-]*)?(?:180|360))?(?![a-z0-9])" +
            @"|(?<![a-z0-9])(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*ab(?![a-z0-9])|(?<![a-z0-9])ab[\s_.-]*(?:(?:vr[\s_.-]*)?(?:180|360)|3d)(?![a-z0-9])" +
            @"|上下[\s_.-]*3d|3d[\s_.-]*上下",
            RxFlags);

        static readonly Regex ContextualAbRe = new Regex(
            @"(?<![a-z0-9])ab(?![a-z0-9])",
            RxFlags);

        static readonly Regex Explicit3DRe = new Regex(
            @"(?<![a-z0-9])3d(?![a-z0-9])",
            RxFlags);

        static readonly Regex ExplicitMonoRe = new Regex(
            @"(?<![a-z0-9])(?:(?:vr[\s_.-]*)?(?:180|360)[\s_.-]*)?(?:mono|2d)(?:[\s_.-]*(?:vr[\s_.-]*)?(?:180|360))?(?![a-z0-9])",
            RxFlags);

        static readonly string[] VideoExtensions =
        {
            ".mp4", ".mkv", ".m4v", ".webm", ".mov", ".avi", ".ts", ".m2ts", ".mts",
            ".flv", ".wmv", ".mpg", ".mpeg", ".m3u8", ".mpd", ".rmvb"
        };

        public static void DecomposeFormat(
            DetectedStereoFormat format,
            out int projectionCode,
            out int stereoLayout,
            out int defaultPackingCode,
            out string projectionName,
            out string stereoModeName)
        {
            switch (format)
            {
                case DetectedStereoFormat.FlatSbsAuto:
                    projectionCode = 0; stereoLayout = 1; defaultPackingCode = 0;
                    projectionName = "flat"; stereoModeName = "sbs"; return;
                case DetectedStereoFormat.FlatTbAuto:
                    projectionCode = 0; stereoLayout = 2; defaultPackingCode = 0;
                    projectionName = "flat"; stereoModeName = "tb"; return;
                case DetectedStereoFormat.FlatSbsHalf:
                    projectionCode = 0; stereoLayout = 1; defaultPackingCode = 1;
                    projectionName = "flat"; stereoModeName = "sbs"; return;
                case DetectedStereoFormat.FlatSbsFull:
                    projectionCode = 0; stereoLayout = 1; defaultPackingCode = 2;
                    projectionName = "flat"; stereoModeName = "sbs"; return;
                case DetectedStereoFormat.FlatTbHalf:
                    projectionCode = 0; stereoLayout = 2; defaultPackingCode = 1;
                    projectionName = "flat"; stereoModeName = "tb"; return;
                case DetectedStereoFormat.FlatTbFull:
                    projectionCode = 0; stereoLayout = 2; defaultPackingCode = 2;
                    projectionName = "flat"; stereoModeName = "tb"; return;
                case DetectedStereoFormat.Vr180Mono:
                    projectionCode = 1; stereoLayout = 0; defaultPackingCode = 0;
                    projectionName = "VR180"; stereoModeName = "mono"; return;
                case DetectedStereoFormat.Vr180Sbs:
                    projectionCode = 1; stereoLayout = 1; defaultPackingCode = 0;
                    projectionName = "VR180"; stereoModeName = "sbs"; return;
                case DetectedStereoFormat.Vr180Tb:
                    projectionCode = 1; stereoLayout = 2; defaultPackingCode = 0;
                    projectionName = "VR180"; stereoModeName = "tb"; return;
                case DetectedStereoFormat.Vr360Mono:
                    projectionCode = 2; stereoLayout = 0; defaultPackingCode = 0;
                    projectionName = "VR360"; stereoModeName = "mono"; return;
                case DetectedStereoFormat.Vr360Sbs:
                    projectionCode = 2; stereoLayout = 1; defaultPackingCode = 0;
                    projectionName = "VR360"; stereoModeName = "sbs"; return;
                case DetectedStereoFormat.Vr360Tb:
                    projectionCode = 2; stereoLayout = 2; defaultPackingCode = 0;
                    projectionName = "VR360"; stereoModeName = "tb"; return;
                default:
                    projectionCode = 0; stereoLayout = 0; defaultPackingCode = 0;
                    projectionName = "flat"; stereoModeName = "mono"; return;
            }
        }

        public static bool IsValidFormatCode(int code)
        {
            return code >= (int)DetectedStereoFormat.Flat2D && code <= (int)DetectedStereoFormat.FlatTbAuto;
        }

        public static DetectedStereoFormat ComposeFormat(int projectionCode, int stereoLayout, int packingCode = 0)
        {
            if (projectionCode == 1)
            {
                if (stereoLayout == 1) return DetectedStereoFormat.Vr180Sbs;
                if (stereoLayout == 2) return DetectedStereoFormat.Vr180Tb;
                return DetectedStereoFormat.Vr180Mono;
            }
            if (projectionCode == 2)
            {
                if (stereoLayout == 1) return DetectedStereoFormat.Vr360Sbs;
                if (stereoLayout == 2) return DetectedStereoFormat.Vr360Tb;
                return DetectedStereoFormat.Vr360Mono;
            }
            if (stereoLayout == 1)
            {
                if (packingCode == 1) return DetectedStereoFormat.FlatSbsHalf;
                if (packingCode == 2) return DetectedStereoFormat.FlatSbsFull;
                return DetectedStereoFormat.FlatSbsAuto;
            }
            if (stereoLayout == 2)
            {
                if (packingCode == 1) return DetectedStereoFormat.FlatTbHalf;
                if (packingCode == 2) return DetectedStereoFormat.FlatTbFull;
                return DetectedStereoFormat.FlatTbAuto;
            }
            return DetectedStereoFormat.Flat2D;
        }

        public static string FormatDisplayLabel(DetectedStereoFormat format)
        {
            switch (format)
            {
                case DetectedStereoFormat.FlatSbsHalf: return "平面 左右 3D（半宽）";
                case DetectedStereoFormat.FlatSbsFull: return "平面 左右 3D（全宽）";
                case DetectedStereoFormat.FlatSbsAuto: return "平面 左右 3D";
                case DetectedStereoFormat.FlatTbHalf: return "平面 上下 3D（半高）";
                case DetectedStereoFormat.FlatTbFull: return "平面 上下 3D（全高）";
                case DetectedStereoFormat.FlatTbAuto: return "平面 上下 3D";
                case DetectedStereoFormat.Vr180Mono: return "VR180 2D";
                case DetectedStereoFormat.Vr180Sbs: return "VR180 左右 3D";
                case DetectedStereoFormat.Vr180Tb: return "VR180 上下 3D";
                case DetectedStereoFormat.Vr360Mono: return "VR360 2D";
                case DetectedStereoFormat.Vr360Sbs: return "VR360 左右 3D";
                case DetectedStereoFormat.Vr360Tb: return "VR360 上下 3D";
                default: return "2D 平面";
            }
        }

        public static string SignalSourceLabel(StereoDetectSignalSource source)
        {
            switch (source)
            {
                case StereoDetectSignalSource.Manual: return "手动覆盖";
                case StereoDetectSignalSource.Filename: return "文件名";
                case StereoDetectSignalSource.AspectRatio: return "比例推测";
                case StereoDetectSignalSource.FrameProbe: return "画面探测";
                default: return "默认";
            }
        }

        public static bool CanRedetectStereoFormat(bool isConvertedStereoTrack, out string blockedReason)
            => CanRedetectStereoFormat(isConvertedStereoTrack, isPartResolutionPending: false, out blockedReason);

        public static bool CanRedetectStereoFormat(
            bool isConvertedStereoTrack,
            bool isPartResolutionPending,
            out string blockedReason)
        {
            if (isPartResolutionPending)
            {
                blockedReason = "正在切换分段，请等待加载完成后再重新识别";
                return false;
            }
            if (isConvertedStereoTrack)
            {
                blockedReason = "当前正在播放 3D 转换轨，请切回原片后再重新识别";
                return false;
            }
            blockedReason = "";
            return true;
        }

        /// <summary>
        /// Converted PC/cached 3D tracks carry synthetic SBS/OU encoding that does not belong to the
        /// original 2D source; and during an async part switch, plugin layout still belongs to the
        /// outgoing part while CurrentMediaKey already points to the target part. Refuse persistence
        /// in both windows so neither state can corrupt the target video's saved record.
        /// </summary>
        public static bool CanPersistManualStereoOverride(
            bool isConvertedStereoTrack,
            bool isPartResolutionPending = false)
        {
            return !isConvertedStereoTrack && !isPartResolutionPending;
        }

        /// <summary>
        /// Verifies that the player's currently applied stereo format belongs to the same media identity
        /// as the active per-video settings key (false while switching parts, after a failed part switch
        /// that left the outgoing plugin layout behind, or whenever the keys disagree).
        /// </summary>
        public static bool IsPartIdentitySynced(
            bool formatAppliedToCurrentPart,
            bool isPartResolutionPending,
            string syncedMediaKey,
            string activeMediaKey)
        {
            if (!formatAppliedToCurrentPart || isPartResolutionPending)
                return false;
            if (!string.IsNullOrEmpty(syncedMediaKey) || !string.IsNullOrEmpty(activeMediaKey))
                return string.Equals(syncedMediaKey ?? "", activeMediaKey ?? "", StringComparison.Ordinal);
            return true;
        }

        /// <summary>
        /// Selects the authoritative candidate name for stereo auto-detection across initial open,
        /// late video dimensions, and manual redetect:
        /// - Always prefers a concrete part filename (AVM / local file).
        /// - For multi-part online feeds, prefers the current part's own PartLabel and does NOT fall
        ///   back to the shared container/feed title (e.g. "movie_HSBS") so sibling parts are never
        ///   mis-tagged as Half-SBS.
        /// - For single-part videos, prefers device file path and title over a generic part label ("P1").
        /// </summary>
        public static string ResolveAutoDetectCandidateName(
            bool isMultiPart,
            string partFilename,
            string partLabel,
            string deviceFilePath,
            string descriptorTitle,
            string feedTitle,
            string mediaUrl)
        {
            if (!string.IsNullOrWhiteSpace(partFilename))
                return partFilename.Trim();

            if (isMultiPart && !string.IsNullOrWhiteSpace(partLabel))
                return partLabel.Trim();

            if (!string.IsNullOrWhiteSpace(deviceFilePath))
                return deviceFilePath.Trim();

            if (!string.IsNullOrWhiteSpace(descriptorTitle))
                return descriptorTitle.Trim();

            if (!string.IsNullOrWhiteSpace(feedTitle))
                return feedTitle.Trim();

            if (!string.IsNullOrWhiteSpace(partLabel))
                return partLabel.Trim();

            if (!string.IsNullOrWhiteSpace(mediaUrl))
                return mediaUrl.Trim();

            return "";
        }

        public static bool ShouldAutoEnterPano(
            int projectionCode,
            bool preferFlatPreview,
            bool alreadyInPano,
            bool autoPanoEvaluated)
        {
            return !autoPanoEvaluated && projectionCode != 0 && !preferFlatPreview && !alreadyInPano;
        }

        public readonly struct OnlinePartIdentity
        {
            public readonly long Cid;
            public readonly int Page;
            public readonly string Label;

            public OnlinePartIdentity(long cid, int page, string label)
            {
                Cid = cid;
                Page = page;
                Label = label ?? "";
            }
        }

        /// <summary>
        /// Strictly matches the active online part by CID (preferred whenever parts carry CIDs)
        /// or Page (only when activeCid &lt;= 0 or parts do not carry CIDs). Never falls back to index 0
        /// on mismatch, so an unrelated first part's label can never pollute the active part's format.
        /// </summary>
        public static bool TryFindVerifiedPartLabel(
            System.Collections.Generic.IReadOnlyList<OnlinePartIdentity> parts,
            long activeCid,
            int activePage,
            out string verifiedLabel)
        {
            verifiedLabel = null;
            if (parts == null || parts.Count == 0) return false;

            if (activeCid > 0)
            {
                bool anyPartHasCid = false;
                for (int i = 0; i < parts.Count; i++)
                {
                    if (parts[i].Cid > 0)
                    {
                        anyPartHasCid = true;
                        if (parts[i].Cid == activeCid)
                        {
                            verifiedLabel = string.IsNullOrWhiteSpace(parts[i].Label) ? null : parts[i].Label.Trim();
                            return true;
                        }
                    }
                }
                if (anyPartHasCid) return false;
            }

            if (activePage > 0)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    if (parts[i].Page == activePage)
                    {
                        verifiedLabel = string.IsNullOrWhiteSpace(parts[i].Label) ? null : parts[i].Label.Trim();
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Unified metadata fallback for online descriptors (both initial open and background part refresh):
        /// never lets a default "flat"/"mono" API descriptor downgrade an already-known VR180/VR360
        /// projection or native SBS/OU layout.
        /// </summary>
        public static void ResolveDescriptorMetadataFallback(
            string descriptorViewType,
            string feedViewType,
            string catalogProjection,
            string descriptorStereoMode,
            bool catalogIsNativeStereo,
            string catalogLayout,
            out int projectionCode,
            out int stereoLayout)
        {
            string existingView = IsPanoramicViewString(feedViewType)
                ? feedViewType
                : (IsPanoramicViewString(catalogProjection)
                    ? catalogProjection
                    : (!string.IsNullOrWhiteSpace(feedViewType) ? feedViewType : catalogProjection));
            bool existingIsPano = IsPanoramicViewString(existingView);
            string descView = (descriptorViewType ?? "").Trim();
            bool descIsFlat = string.Equals(descView, "flat", StringComparison.OrdinalIgnoreCase);

            string effectiveView = (!string.IsNullOrWhiteSpace(descView) && !(descIsFlat && existingIsPano))
                ? descView
                : (existingView ?? "flat");

            int descLayout = ParseStereoLayoutName(descriptorStereoMode);
            int catalogParsedLayout = ParseStereoLayoutName(catalogLayout);
            string effectiveStereo = descLayout != 0
                ? descriptorStereoMode
                : (catalogIsNativeStereo
                    ? (catalogParsedLayout != 0 ? catalogLayout : "sbs")
                    : "mono");

            ResolveMetadataFallback(
                effectiveView,
                effectiveStereo,
                catalogIsNativeStereo,
                IsPanoramicViewString(effectiveView),
                out projectionCode,
                out stereoLayout);
        }

        static bool IsPanoramicViewString(string view) =>
            !string.IsNullOrWhiteSpace(view) &&
            (view.IndexOf("180", StringComparison.OrdinalIgnoreCase) >= 0 ||
             view.IndexOf("360", StringComparison.OrdinalIgnoreCase) >= 0 ||
             view.IndexOf("equirect", StringComparison.OrdinalIgnoreCase) >= 0);

        public static void ResolveMetadataFallback(
            string viewType,
            string stereoMode,
            bool isNativeStereo,
            bool isVrHint,
            out int projectionCode,
            out int stereoLayout)
        {
            string v = (viewType ?? "").Trim();
            if (v.IndexOf("360", StringComparison.OrdinalIgnoreCase) >= 0 ||
                v.Equals("equirectangular", StringComparison.OrdinalIgnoreCase))
            {
                projectionCode = 2;
            }
            else if (v.IndexOf("180", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     v.IndexOf("equirect", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                projectionCode = 1;
            }
            else if (isVrHint)
            {
                projectionCode = 1;
            }
            else
            {
                projectionCode = 0;
            }

            int parsedLayout = ParseStereoLayoutName(stereoMode);
            string s = (stereoMode ?? "").Trim().ToLowerInvariant();
            if (parsedLayout != 0)
                stereoLayout = parsedLayout;
            else if (projectionCode != 0 && s != "mono" && s != "2d" && (isVrHint || isNativeStereo))
                stereoLayout = 1;
            else
                stereoLayout = 0;
        }

        public static int ParseStereoLayoutName(string layout)
        {
            if (string.IsNullOrWhiteSpace(layout)) return 0;
            string s = layout.Trim();
            if (string.Equals(s, "sbs", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(s, "tb", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "ou", StringComparison.OrdinalIgnoreCase)) return 2;
            return 0;
        }

        internal static StereoPacking ResolveFlatDisplayPacking(
            int stereoLayout,
            StereoPacking overridePacking,
            bool enableFilenameHint,
            params string[] candidateNames)
        {
            if (overridePacking != StereoPacking.Auto) return overridePacking;
            if (!enableFilenameHint || stereoLayout == 0 || candidateNames == null) return StereoPacking.Auto;
            for (int i = 0; i < candidateNames.Length; i++)
            {
                var hint = StereoAspect.Hint(stereoLayout, candidateNames[i]);
                if (hint != StereoPacking.Auto) return hint;
            }
            return StereoPacking.Auto;
        }

        /// <summary>
        /// Part-aware packing resolution: checks part-specific filename/label first and refuses to fall
        /// back to shared series/feed titles when a multi-part feed provides a distinct part filename/label
        /// (preventing a shared "movie_HSBS" title from stretching an unlabeled Full-SBS sibling part).
        /// </summary>
        internal static StereoPacking ResolveFlatDisplayPacking(
            int stereoLayout,
            StereoPacking overridePacking,
            bool enableFilenameHint,
            bool hasDistinctPartIdentity,
            string partFilename,
            string partLabel,
            string descriptorTitle,
            string feedTitle)
        {
            if (overridePacking != StereoPacking.Auto) return overridePacking;
            if (!enableFilenameHint || stereoLayout == 0) return StereoPacking.Auto;

            var partHint = ResolveFlatDisplayPacking(stereoLayout, StereoPacking.Auto, true, partFilename, partLabel);
            if (partHint != StereoPacking.Auto) return partHint;

            bool hasPartSpecificName = !string.IsNullOrWhiteSpace(partFilename) || !string.IsNullOrWhiteSpace(partLabel);
            if (hasDistinctPartIdentity && hasPartSpecificName)
                return StereoPacking.Auto;

            return ResolveFlatDisplayPacking(stereoLayout, StereoPacking.Auto, true, descriptorTitle, feedTitle);
        }

        /// <summary>
        /// Resolves a per-video persisted override record, preserving EyesSwapped explicitly stored
        /// in the record or falling back to filename _RL detection for legacy records without the field.
        /// </summary>
        public static bool TryResolveSavedOverride(
            int? savedModeCode,
            bool? savedEyesSwapped,
            string filename,
            int videoWidth,
            int videoHeight,
            StereoAutoDetectOptions options,
            out StereoAutoDetectResult result)
        {
            result = null;
            if (!savedModeCode.HasValue || !IsValidFormatCode(savedModeCode.Value))
                return false;

            var opts = options ?? StereoAutoDetectOptions.Defaults;
            DetectedStereoFormat savedFmt = (DetectedStereoFormat)savedModeCode.Value;
            DecomposeFormat(savedFmt, out _, out int layout, out _, out _, out _);

            bool eyesSwapped = false;
            if (layout != 0)
            {
                if (savedEyesSwapped.HasValue)
                {
                    eyesSwapped = savedEyesSwapped.Value;
                }
                else if (opts.EnableFilenameDetection)
                {
                    var fromName = DetectFromFilename(filename, videoWidth, videoHeight);
                    eyesSwapped = fromName.EyesSwapped;
                }
            }

            result = Detect(new StereoAutoDetectInput
            {
                Filename = filename ?? "",
                VideoWidth = videoWidth,
                VideoHeight = videoHeight,
                HasManualOverride = true,
                ManualFormat = savedFmt,
                ManualEyesSwapped = eyesSwapped
            }, opts);
            return true;
        }

        static StereoAutoDetectResult BuildResult(
            DetectedStereoFormat format,
            StereoDetectSignalSource source,
            float confidence,
            string reason,
            int packingOverride = -1,
            bool eyesSwapped = false)
        {
            DecomposeFormat(format, out int proj, out int layout, out int defaultPacking, out string projName, out string stereoName);
            int packing = packingOverride >= 0 ? Math.Clamp(packingOverride, 0, 2) : defaultPacking;
            return new StereoAutoDetectResult
            {
                Format = format,
                ProjectionCode = proj,
                StereoLayout = layout,
                PackingCode = packing,
                ProjectionName = projName,
                StereoModeName = stereoName,
                EyesSwapped = layout != 0 && eyesSwapped,
                SignalSource = source,
                Confidence = Math.Clamp(confidence, 0f, 1f),
                Reason = reason ?? ""
            };
        }

        public static StereoAutoDetectResult Detect(StereoAutoDetectInput input, StereoAutoDetectOptions options = null)
        {
            var opts = options ?? StereoAutoDetectOptions.Defaults;
            if (input == null)
                return BuildResult(DetectedStereoFormat.Flat2D, StereoDetectSignalSource.Default, 0f, "default_flat_2d");

            // Priority 0: Manual user override ALWAYS wins.
            if (input.HasManualOverride)
            {
                return BuildResult(
                    input.ManualFormat,
                    StereoDetectSignalSource.Manual,
                    1f,
                    "manual_override",
                    input.ManualPackingCode,
                    input.ManualEyesSwapped);
            }

            // Priority 1: Filename / tag matching.
            if (opts.EnableFilenameDetection)
            {
                var fromName = DetectFromFilename(input.Filename, input.VideoWidth, input.VideoHeight);
                if (fromName.SignalSource == StereoDetectSignalSource.Filename)
                    return fromName;
            }

            // Priority 2: Optional frame-similarity pixel probe.
            if (opts.EnableFrameProbe && input.FrameProbe.HasValue && input.FrameProbe.Value.HasStereoDetection)
            {
                return ResolveFromFrameProbe(input.FrameProbe.Value, input.VideoWidth, input.VideoHeight);
            }

            // Priority 3: Optional conservative aspect-ratio heuristic.
            if (opts.EnableAspectRatioHeuristic)
            {
                var fromAspect = DetectFromAspectRatio(input.VideoWidth, input.VideoHeight, opts.TwoToOneFallbackFormat);
                if (fromAspect.SignalSource == StereoDetectSignalSource.AspectRatio)
                    return fromAspect;
            }

            return BuildResult(DetectedStereoFormat.Flat2D, StereoDetectSignalSource.Default, 0f, "default_flat_2d");
        }

        public static StereoAutoDetectResult Detect(
            string filename,
            int videoWidth = 0,
            int videoHeight = 0,
            bool hasManualOverride = false,
            DetectedStereoFormat manualFormat = DetectedStereoFormat.Flat2D,
            StereoAutoDetectOptions options = null,
            ReadOnlySpan<byte> frameLuma = default,
            int frameWidth = 0,
            int frameHeight = 0)
        {
            var opts = options ?? StereoAutoDetectOptions.Defaults;
            FrameLumaProbeResult? probe = null;
            if (!hasManualOverride && opts.EnableFrameProbe && !frameLuma.IsEmpty && frameWidth > 0 && frameHeight > 0)
                probe = AnalyzeFrameLuma(frameLuma, frameWidth, frameHeight);

            return Detect(new StereoAutoDetectInput
            {
                Filename = filename ?? "",
                VideoWidth = videoWidth,
                VideoHeight = videoHeight,
                HasManualOverride = hasManualOverride,
                ManualFormat = manualFormat,
                FrameProbe = probe
            }, opts);
        }

        static string ExtractMatchTarget(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();

            // Strip query/fragment on URLs, then always strip any directory prefix (absolute, relative, or URL)
            // so folder names like "VR180/ordinary.mp4" never pollute file detection.
            int q = s.IndexOf('?');
            if (q >= 0 && (s.IndexOf("://", StringComparison.Ordinal) >= 0 || s.IndexOf('/') >= 0))
                s = s.Substring(0, q);
            int f = s.IndexOf('#');
            if (f >= 0 && (s.IndexOf("://", StringComparison.Ordinal) >= 0 || s.IndexOf('/') >= 0))
                s = s.Substring(0, f);

            int slash = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
            if (slash >= 0 && slash < s.Length - 1)
                s = s.Substring(slash + 1);

            // Strip common video file extension so trailing tokens match cleanly.
            for (int i = 0; i < VideoExtensions.Length; i++)
            {
                string ext = VideoExtensions[i];
                if (s.Length > ext.Length && s.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(0, s.Length - ext.Length);
                    break;
                }
            }
            return s;
        }

        public static StereoAutoDetectResult DetectFromFilename(string filename, int videoWidth = 0, int videoHeight = 0)
        {
            string target = ExtractMatchTarget(filename);
            if (target.Length == 0)
                return BuildResult(DetectedStereoFormat.Flat2D, StereoDetectSignalSource.Default, 0f, "default_flat_2d");

            bool match180 = Vr180ExplicitRe.IsMatch(target);
            bool match360 = Vr360ExplicitRe.IsMatch(target);
            // If both somehow match (e.g. "360x180"), 360x180 is VR360 equirectangular, not VR180.
            if (match360 && target.IndexOf("360x180", StringComparison.OrdinalIgnoreCase) >= 0)
                match180 = false;

            bool halfSbs = HalfSbsRe.IsMatch(target);
            bool fullSbs = FullSbsRe.IsMatch(target);
            bool genericSbs = !halfSbs && !fullSbs && GenericSbsRe.IsMatch(target);
            bool anySbs = halfSbs || fullSbs || genericSbs;
            bool eyesSwapped = anySbs && SwappedRlRe.IsMatch(target);

            bool halfTb = HalfTbRe.IsMatch(target);
            bool fullTb = FullTbRe.IsMatch(target);
            bool has3D = Explicit3DRe.IsMatch(target);
            bool genericTb = !halfTb && !fullTb &&
                (GenericTbRe.IsMatch(target) || ((has3D || match180 || match360) && ContextualAbRe.IsMatch(target)));
            bool anyTb = halfTb || fullTb || genericTb;

            bool hasMono = ExplicitMonoRe.IsMatch(target);
            double aspect = (videoWidth > 0 && videoHeight > 0) ? (double)videoWidth / videoHeight : 0d;

            // VR360
            if (match360 && !match180)
            {
                if (anyTb)
                    return BuildResult(DetectedStereoFormat.Vr360Tb, StereoDetectSignalSource.Filename, 0.96f, "filename:vr360+tb");
                if (anySbs)
                    return BuildResult(DetectedStereoFormat.Vr360Sbs, StereoDetectSignalSource.Filename, 0.95f, eyesSwapped ? "filename:vr360+rl" : "filename:vr360+sbs", -1, eyesSwapped);
                if (has3D && !hasMono)
                {
                    bool square360 = aspect > 0.85d && aspect <= 1.25d;
                    return BuildResult(
                        square360 ? DetectedStereoFormat.Vr360Tb : DetectedStereoFormat.Vr360Sbs,
                        StereoDetectSignalSource.Filename,
                        0.88f,
                        square360 ? "filename:vr360+3d_square_tb" : "filename:vr360+3d_sbs");
                }
                return BuildResult(DetectedStereoFormat.Vr360Mono, StereoDetectSignalSource.Filename, 0.93f, "filename:vr360_mono");
            }

            // VR180
            if (match180)
            {
                if (anyTb)
                    return BuildResult(DetectedStereoFormat.Vr180Tb, StereoDetectSignalSource.Filename, 0.96f, "filename:vr180+tb");
                if (hasMono && !anySbs && !has3D)
                    return BuildResult(DetectedStereoFormat.Vr180Mono, StereoDetectSignalSource.Filename, 0.92f, "filename:vr180_mono");
                return BuildResult(
                    DetectedStereoFormat.Vr180Sbs,
                    StereoDetectSignalSource.Filename,
                    anySbs ? 0.97f : 0.91f,
                    anySbs ? (eyesSwapped ? "filename:vr180+rl" : "filename:vr180+sbs") : "filename:vr180_default_sbs",
                    -1,
                    eyesSwapped);
            }

            // Flat Stereo: TB/OU
            if (anyTb && !anySbs)
            {
                if (halfTb)
                    return BuildResult(DetectedStereoFormat.FlatTbHalf, StereoDetectSignalSource.Filename, has3D ? 0.97f : 0.94f, "filename:htb");
                if (fullTb)
                    return BuildResult(DetectedStereoFormat.FlatTbFull, StereoDetectSignalSource.Filename, has3D ? 0.97f : 0.94f, "filename:ftb");
                bool looksFullTb = aspect > 0d && aspect <= 1.05d && videoHeight >= 1440;
                return BuildResult(
                    looksFullTb ? DetectedStereoFormat.FlatTbFull : DetectedStereoFormat.FlatTbAuto,
                    StereoDetectSignalSource.Filename,
                    has3D ? 0.94f : 0.88f,
                    "filename:tb");
            }

            // Flat Stereo: SBS
            if (anySbs)
            {
                if (halfSbs)
                    return BuildResult(DetectedStereoFormat.FlatSbsHalf, StereoDetectSignalSource.Filename, has3D ? 0.97f : 0.94f, "filename:hsbs", -1, eyesSwapped);
                if (fullSbs)
                    return BuildResult(DetectedStereoFormat.FlatSbsFull, StereoDetectSignalSource.Filename, has3D ? 0.97f : 0.94f, "filename:fsbs", -1, eyesSwapped);
                bool looksFullSbs = aspect >= 3.0d && videoWidth >= 1920;
                return BuildResult(
                    looksFullSbs ? DetectedStereoFormat.FlatSbsFull : DetectedStereoFormat.FlatSbsAuto,
                    StereoDetectSignalSource.Filename,
                    has3D ? 0.94f : 0.88f,
                    eyesSwapped ? "filename:rl" : "filename:sbs",
                    -1,
                    eyesSwapped);
            }

            // Bare "3D" tag paired with unmistakable full-SBS aspect (>= 3.2:1)
            if (has3D && !hasMono && aspect >= 3.2d && aspect <= 5.2d && videoWidth >= 1920)
            {
                return BuildResult(DetectedStereoFormat.FlatSbsFull, StereoDetectSignalSource.Filename, 0.85f, "filename:3d+wide_sbs");
            }

            // Explicit 2D / Mono tag locks Flat2D so downstream heuristics do not override it.
            if (hasMono && !has3D)
            {
                return BuildResult(DetectedStereoFormat.Flat2D, StereoDetectSignalSource.Filename, 0.90f, "filename:explicit_2d");
            }

            return BuildResult(DetectedStereoFormat.Flat2D, StereoDetectSignalSource.Default, 0f, "default_flat_2d");
        }

        /// <summary>
        /// Conservative aspect-ratio fallback heuristic (default OFF):
        /// - 32:9 / ultra-wide full-SBS (aspect in [3.20, 5.20], width >= 1920) -> FlatSbsFull
        /// - Exact 2:1 high-res (aspect ≈ 2.00 ± 0.04, width >= 2880) -> configurable VR180 SBS / VR360 Mono
        /// Normal 16:9 (1.78), 1.85:1, 21:9 (2.33..2.39), 2.40:1 cinema widescreen, and portrait videos ALWAYS remain Flat2D.
        /// </summary>
        public static StereoAutoDetectResult DetectFromAspectRatio(
            int videoWidth,
            int videoHeight,
            DetectedStereoFormat twoToOneFallback = DetectedStereoFormat.Vr180Sbs)
        {
            if (videoWidth <= 0 || videoHeight <= 0)
                return BuildResult(DetectedStereoFormat.Flat2D, StereoDetectSignalSource.Default, 0f, "default_flat_2d");

            double aspect = (double)videoWidth / videoHeight;

            // 32:9 (3.556) or 2*2.39 (4.78) full-SBS; strictly above 2.76:1 cinema widescreen.
            if (videoWidth >= 1920 && aspect >= 3.20d && aspect <= 5.20d)
            {
                float conf = Math.Abs(aspect - (32.0 / 9.0)) <= 0.12d ? 0.74f : 0.66f;
                return BuildResult(DetectedStereoFormat.FlatSbsFull, StereoDetectSignalSource.AspectRatio, conf, "aspect:full_sbs", 2);
            }

            // High-res exact 2:1 (e.g. 2880x1440, 3840x1920, 4096x2048, 5760x2880, 7680x3840).
            // Small epsilon (1e-4) keeps exact rational bounds like 2940x1500 (1.96) and 3060x1500 (2.04) consistent.
            if (videoWidth >= 2880 && Math.Abs(aspect - 2.0d) <= 0.04d + 1e-4d)
            {
                var target = (twoToOneFallback == DetectedStereoFormat.Vr360Mono || twoToOneFallback == DetectedStereoFormat.Vr180Sbs)
                    ? twoToOneFallback
                    : DetectedStereoFormat.Vr180Sbs;
                string reason = target == DetectedStereoFormat.Vr360Mono ? "aspect:2to1_vr360_mono" : "aspect:2to1_vr180_sbs";
                return BuildResult(target, StereoDetectSignalSource.AspectRatio, 0.55f, reason);
            }

            return BuildResult(DetectedStereoFormat.Flat2D, StereoDetectSignalSource.Default, 0f, "default_flat_2d");
        }

        static StereoAutoDetectResult ResolveFromFrameProbe(FrameLumaProbeResult probe, int videoWidth, int videoHeight)
        {
            double aspect = (videoWidth > 0 && videoHeight > 0) ? (double)videoWidth / videoHeight : 0d;

            if (probe.DetectedStereoLayout == 1)
            {
                if (videoWidth >= 2880 && Math.Abs(aspect - 2.0d) <= 0.06d)
                    return BuildResult(DetectedStereoFormat.Vr180Sbs, StereoDetectSignalSource.FrameProbe, probe.Confidence, "frame_probe:vr180_sbs", 0);
                if (videoWidth >= 1920 && aspect >= 3.0d)
                    return BuildResult(DetectedStereoFormat.FlatSbsFull, StereoDetectSignalSource.FrameProbe, probe.Confidence, "frame_probe:full_sbs", 2);
                return BuildResult(DetectedStereoFormat.FlatSbsHalf, StereoDetectSignalSource.FrameProbe, probe.Confidence, "frame_probe:sbs", 1);
            }

            if (probe.DetectedStereoLayout == 2)
            {
                if (videoWidth >= 2048 && Math.Abs(aspect - 1.0d) <= 0.08d)
                    return BuildResult(DetectedStereoFormat.Vr360Tb, StereoDetectSignalSource.FrameProbe, probe.Confidence, "frame_probe:vr360_tb", 0);
                if (videoHeight >= 1440 && aspect > 0d && aspect <= 1.05d)
                    return BuildResult(DetectedStereoFormat.FlatTbFull, StereoDetectSignalSource.FrameProbe, probe.Confidence, "frame_probe:full_tb", 2);
                return BuildResult(DetectedStereoFormat.FlatTbHalf, StereoDetectSignalSource.FrameProbe, probe.Confidence, "frame_probe:tb", 1);
            }

            return BuildResult(DetectedStereoFormat.Flat2D, StereoDetectSignalSource.Default, 0f, "default_flat_2d");
        }

        // ==================== Optional Frame Luma Similarity Probe ====================

        /// <summary>
        /// Analyzes a downsampled 8-bit luma frame (row-major, 0..255) for SBS (left/right)
        /// or TB (top/bottom) stereo correlation + MAD, rejecting dark/uniform/1D-striped frames.
        /// Allocation-free so it can run safely on a sampled frame in Wave 1B.
        /// </summary>
        public static FrameLumaProbeResult AnalyzeFrameLuma(ReadOnlySpan<byte> luma, int width, int height)
        {
            if (width < 8 || height < 8 || (long)width * (long)height > luma.Length)
            {
                return new FrameLumaProbeResult
                {
                    DetectedStereoLayout = 0,
                    IsUniformOrDark = true,
                    Reason = "invalid_frame"
                };
            }

            return AnalyzeFrameCore(luma, default, useByte: true, width, height);
        }

        /// <summary>
        /// Float overload accepting luma in [0..1] (or [0..255], automatically scaled if max > 1.5).
        /// </summary>
        public static FrameLumaProbeResult AnalyzeFrameLuma(ReadOnlySpan<float> luma, int width, int height)
        {
            if (width < 8 || height < 8 || (long)width * (long)height > luma.Length)
            {
                return new FrameLumaProbeResult
                {
                    DetectedStereoLayout = 0,
                    IsUniformOrDark = true,
                    Reason = "invalid_frame"
                };
            }

            return AnalyzeFrameCore(default, luma, useByte: false, width, height);
        }

        static FrameLumaProbeResult AnalyzeFrameCore(
            ReadOnlySpan<byte> byteLuma,
            ReadOnlySpan<float> floatLuma,
            bool useByte,
            int width,
            int height)
        {
            int total = width * height;
            float invScale = 1f / 255f;
            if (!useByte)
            {
                float maxVal = 0f;
                for (int i = 0; i < total; i++)
                {
                    float v = floatLuma[i];
                    if (float.IsFinite(v) && v > maxVal) maxVal = v;
                }
                invScale = maxVal > 1.5f ? (1f / 255f) : 1f;
            }

            double sum = 0d;
            double sumSq = 0d;
            for (int i = 0; i < total; i++)
            {
                double v = ReadNormalized(byteLuma, floatLuma, useByte, invScale, i);
                sum += v;
                sumSq += v * v;
            }
            double mean = sum / total;
            double variance = Math.Max(0d, sumSq / total - mean * mean);
            double stdDev = Math.Sqrt(variance);

            if (mean < 0.04d || mean > 0.96d || stdDev < 0.04d)
            {
                return new FrameLumaProbeResult
                {
                    DetectedStereoLayout = 0,
                    MeanLuma = (float)mean,
                    StdDevLuma = (float)stdDev,
                    IsUniformOrDark = true,
                    Reason = mean < 0.04d ? "dark_frame" : (mean > 0.96d ? "overexposed_frame" : "uniform_frame")
                };
            }

            int halfW = width / 2;
            int halfH = height / 2;

            // Require genuine 2D texture (both horizontal and vertical edges) so 1D stripes / gradients
            // can never trigger false SBS or TB stereo matches.
            double horizEdge = ComputeHorizontalEdgeEnergy(byteLuma, floatLuma, useByte, invScale, width, height, halfW);
            double vertEdge = ComputeVerticalEdgeEnergy(byteLuma, floatLuma, useByte, invScale, width, height, halfH);
            if (horizEdge < 0.015d || vertEdge < 0.015d)
            {
                return new FrameLumaProbeResult
                {
                    DetectedStereoLayout = 0,
                    MeanLuma = (float)mean,
                    StdDevLuma = (float)stdDev,
                    IsUniformOrDark = false,
                    Reason = "low_2d_texture"
                };
            }

            int maxShiftSbsX = Math.Min(3, Math.Max(1, halfW / 16));
            EvaluateSbsBestShift(
                byteLuma, floatLuma, useByte, invScale, width, height, halfW, maxShiftSbsX,
                out double sbsCorr, out double sbsMad);

            // Top-Bottom stereo pairs have horizontal (X-axis) disparity between top eye and bottom eye.
            int maxShiftTbX = Math.Min(3, Math.Max(1, width / 32));
            EvaluateTbBestHorizontalShift(
                byteLuma, floatLuma, useByte, invScale, width, halfH, maxShiftTbX,
                out double tbCorr, out double tbMad);

            double sbsScore = sbsCorr > 0d
                ? (0.60d * Math.Clamp(sbsCorr, 0d, 1d) + 0.40d * Math.Clamp(1d - sbsMad, 0d, 1d))
                : 0d;

            double tbScore = tbCorr > 0d
                ? (0.60d * Math.Clamp(tbCorr, 0d, 1d) + 0.40d * Math.Clamp(1d - tbMad, 0d, 1d))
                : 0d;

            const double MinScore = 0.78d;
            const double MinCorr = 0.65d;
            const double MaxMad = 0.16d;
            const double MinAxisMargin = 0.12d;

            bool sbsValid = sbsCorr >= MinCorr && sbsMad <= MaxMad && sbsScore >= MinScore;
            bool tbValid = tbCorr >= MinCorr && tbMad <= MaxMad && tbScore >= MinScore;

            int detectedLayout = 0;
            float confidence = 0f;
            string reason = "2d_or_inconclusive";

            if (sbsValid && (sbsScore - tbScore) >= MinAxisMargin)
            {
                detectedLayout = 1;
                confidence = (float)Math.Clamp(sbsScore, 0.65d, 0.96d);
                reason = "frame_sbs_match";
            }
            else if (tbValid && (tbScore - sbsScore) >= MinAxisMargin)
            {
                detectedLayout = 2;
                confidence = (float)Math.Clamp(tbScore, 0.65d, 0.96d);
                reason = "frame_tb_match";
            }
            else if (sbsValid && tbValid)
            {
                reason = "ambiguous_repeating_pattern";
            }

            return new FrameLumaProbeResult
            {
                DetectedStereoLayout = detectedLayout,
                Confidence = confidence,
                SbsScore = (float)sbsScore,
                TbScore = (float)tbScore,
                SbsCorrelation = (float)sbsCorr,
                TbCorrelation = (float)tbCorr,
                SbsMad = (float)sbsMad,
                TbMad = (float)tbMad,
                MeanLuma = (float)mean,
                StdDevLuma = (float)stdDev,
                IsUniformOrDark = false,
                Reason = reason
            };
        }

        static double ReadNormalized(
            ReadOnlySpan<byte> byteLuma,
            ReadOnlySpan<float> floatLuma,
            bool useByte,
            float invScale,
            int index)
        {
            if (useByte) return byteLuma[index] * invScale;
            float v = floatLuma[index];
            if (!float.IsFinite(v)) return 0d;
            double scaled = v * invScale;
            if (scaled < 0d) return 0d;
            if (scaled > 1d) return 1d;
            return scaled;
        }

        static double ComputeHorizontalEdgeEnergy(
            ReadOnlySpan<byte> byteLuma,
            ReadOnlySpan<float> floatLuma,
            bool useByte,
            float invScale,
            int width,
            int height,
            int halfW)
        {
            double sum = 0d;
            int count = 0;
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < halfW - 1; x++)
                {
                    double a = ReadNormalized(byteLuma, floatLuma, useByte, invScale, row + x);
                    double b = ReadNormalized(byteLuma, floatLuma, useByte, invScale, row + x + 1);
                    sum += Math.Abs(a - b);
                    count++;
                }
            }
            return count > 0 ? sum / count : 0d;
        }

        static double ComputeVerticalEdgeEnergy(
            ReadOnlySpan<byte> byteLuma,
            ReadOnlySpan<float> floatLuma,
            bool useByte,
            float invScale,
            int width,
            int height,
            int halfH)
        {
            double sum = 0d;
            int count = 0;
            for (int y = 0; y < halfH - 1; y++)
            {
                int rowA = y * width;
                int rowB = (y + 1) * width;
                for (int x = 0; x < width; x++)
                {
                    double a = ReadNormalized(byteLuma, floatLuma, useByte, invScale, rowA + x);
                    double b = ReadNormalized(byteLuma, floatLuma, useByte, invScale, rowB + x);
                    sum += Math.Abs(a - b);
                    count++;
                }
            }
            return count > 0 ? sum / count : 0d;
        }

        static void EvaluateSbsBestShift(
            ReadOnlySpan<byte> byteLuma,
            ReadOnlySpan<float> floatLuma,
            bool useByte,
            float invScale,
            int width,
            int height,
            int halfW,
            int maxShiftX,
            out double bestCorr,
            out double bestMad)
        {
            bestCorr = -1d;
            bestMad = 1d;
            double bestMetric = double.NegativeInfinity;

            for (int dx = -maxShiftX; dx <= maxShiftX; dx++)
            {
                int xStart = Math.Max(0, -dx);
                int xEnd = Math.Min(halfW, halfW - dx);
                if (xEnd - xStart < 4) continue;

                double sumA = 0d, sumB = 0d, sumA2 = 0d, sumB2 = 0d, sumAB = 0d, sumAbs = 0d;
                int count = 0;

                for (int y = 0; y < height; y++)
                {
                    int row = y * width;
                    for (int x = xStart; x < xEnd; x++)
                    {
                        double a = ReadNormalized(byteLuma, floatLuma, useByte, invScale, row + x);
                        double b = ReadNormalized(byteLuma, floatLuma, useByte, invScale, row + halfW + x + dx);
                        sumA += a;
                        sumB += b;
                        sumA2 += a * a;
                        sumB2 += b * b;
                        sumAB += a * b;
                        sumAbs += Math.Abs(a - b);
                        count++;
                    }
                }
                if (count == 0) continue;

                double corr = ComputePearson(sumA, sumB, sumA2, sumB2, sumAB, count);
                double mad = sumAbs / count;
                double metric = 0.60d * corr + 0.40d * (1d - mad);
                if (metric > bestMetric)
                {
                    bestMetric = metric;
                    bestCorr = corr;
                    bestMad = mad;
                }
            }
        }

        static void EvaluateTbBestHorizontalShift(
            ReadOnlySpan<byte> byteLuma,
            ReadOnlySpan<float> floatLuma,
            bool useByte,
            float invScale,
            int width,
            int halfH,
            int maxShiftX,
            out double bestCorr,
            out double bestMad)
        {
            bestCorr = -1d;
            bestMad = 1d;
            double bestMetric = double.NegativeInfinity;

            for (int dx = -maxShiftX; dx <= maxShiftX; dx++)
            {
                int xStart = Math.Max(0, -dx);
                int xEnd = Math.Min(width, width - dx);
                if (xEnd - xStart < 4) continue;

                double sumA = 0d, sumB = 0d, sumA2 = 0d, sumB2 = 0d, sumAB = 0d, sumAbs = 0d;
                int count = 0;

                for (int y = 0; y < halfH; y++)
                {
                    int rowA = y * width;
                    int rowB = (halfH + y) * width;
                    for (int x = xStart; x < xEnd; x++)
                    {
                        double a = ReadNormalized(byteLuma, floatLuma, useByte, invScale, rowA + x);
                        double b = ReadNormalized(byteLuma, floatLuma, useByte, invScale, rowB + x + dx);
                        sumA += a;
                        sumB += b;
                        sumA2 += a * a;
                        sumB2 += b * b;
                        sumAB += a * b;
                        sumAbs += Math.Abs(a - b);
                        count++;
                    }
                }
                if (count == 0) continue;

                double corr = ComputePearson(sumA, sumB, sumA2, sumB2, sumAB, count);
                double mad = sumAbs / count;
                double metric = 0.60d * corr + 0.40d * (1d - mad);
                if (metric > bestMetric)
                {
                    bestMetric = metric;
                    bestCorr = corr;
                    bestMad = mad;
                }
            }
        }

        static double ComputePearson(double sumA, double sumB, double sumA2, double sumB2, double sumAB, int n)
        {
            if (n <= 1) return 0d;
            double meanA = sumA / n;
            double meanB = sumB / n;
            double varA = Math.Max(0d, sumA2 / n - meanA * meanA);
            double varB = Math.Max(0d, sumB2 / n - meanB * meanB);
            double denom = Math.Sqrt(varA * varB);
            if (denom < 1e-6d) return 0d;
            double cov = sumAB / n - meanA * meanB;
            return Math.Clamp(cov / denom, -1d, 1d);
        }
    }

    internal struct ResolvedStereoPartFormat
    {
        public int ProjectionCode;
        public int StereoLayout;
        public StereoPacking Packing;
        public bool EyesSwapped;
        public ManualFormat ManualFormat;
        public bool PreferFlatPreview;
        public StereoDetectSignalSource Source;

        public bool IsVr => ProjectionCode != 0;
        public bool IsStereo => StereoLayout != 0;
    }

    /// <summary>
    /// Isolates the 3 stereo/projection format layers across multi-part playback so
    /// per-part persisted overrides and per-part auto-detection NEVER leak across parts
    /// and NEVER clobber genuine session-level manual choices:
    ///   1. Session Manual (per-axis; survives part switches, cleared on new video or redetect)
    ///   2. Current-Part Persisted Override (unconditionally cleared on BeginPartSwitch)
    ///   3. Current-Part Auto-Detect (unconditionally cleared on BeginPartSwitch)
    /// </summary>
    internal sealed class StereoPartOverrideState
    {
        // Layer 1: Session Manual (survives part switches; independent axes)
        public int? SessionProjection { get; private set; }
        public int? SessionLayout { get; private set; }
        public ManualFormat SessionManualFormat { get; private set; }
        public StereoPacking? SessionPacking { get; private set; }
        public bool? SessionEyesSwapped { get; private set; }
        public bool? SessionPreferFlat { get; private set; }

        // Layer 2: Current-Part Persisted Override (strictly part-scoped)
        public bool HasPersistedOverride { get; private set; }
        public int PersistedProjection { get; private set; }
        public int PersistedLayout { get; private set; }
        public StereoPacking PersistedPacking { get; private set; }
        public bool PersistedEyesSwapped { get; private set; }
        public ManualFormat PersistedManualFormat { get; private set; }
        public bool PersistedPreferFlat { get; private set; }

        // Layer 3: Current-Part Auto-Detect (strictly part-scoped)
        public bool HasAutoDetect { get; private set; }
        public int AutoProjection { get; private set; }
        public int AutoLayout { get; private set; }
        public StereoPacking AutoPacking { get; private set; }
        public bool AutoEyesSwapped { get; private set; }
        public StereoDetectSignalSource AutoSignalSource { get; private set; }

        public bool HasSessionProjection => SessionProjection.HasValue;
        public bool HasSessionLayout => SessionLayout.HasValue;
        public bool HasSessionPacking => SessionPacking.HasValue;
        public bool HasAnyManualOverride =>
            HasPersistedOverride || SessionProjection.HasValue || SessionLayout.HasValue || SessionPacking.HasValue;

        public ManualFormat EffectiveManualFormat =>
            HasPersistedOverride ? PersistedManualFormat
            : (SessionLayout.HasValue ? SessionManualFormat : ManualFormat.Auto);

        public StereoPacking EffectivePacking =>
            HasPersistedOverride ? PersistedPacking
            : (SessionPacking ?? (HasAutoDetect ? AutoPacking : StereoPacking.Auto));

        public bool EffectivePreferFlat =>
            HasPersistedOverride ? PersistedPreferFlat : (SessionPreferFlat ?? false);

        public void ResetForNewVideo()
        {
            SessionProjection = null;
            SessionLayout = null;
            SessionManualFormat = ManualFormat.Auto;
            SessionPacking = null;
            SessionEyesSwapped = null;
            SessionPreferFlat = null;
            ClearPartLayers();
        }

        public void ClearAllForRedetect()
        {
            ResetForNewVideo();
        }

        public void BeginPartSwitch()
        {
            // Unconditionally clear part-scoped persisted and auto-detect layers.
            // Session Manual stays completely intact for subsequent parts without saved records.
            ClearPartLayers();
        }

        public void ClearAutoDetect()
        {
            HasAutoDetect = false;
            AutoProjection = 0;
            AutoLayout = 0;
            AutoPacking = StereoPacking.Auto;
            AutoEyesSwapped = false;
            AutoSignalSource = StereoDetectSignalSource.Default;
        }

        void ClearPartLayers()
        {
            HasPersistedOverride = false;
            PersistedProjection = 0;
            PersistedLayout = 0;
            PersistedPacking = StereoPacking.Auto;
            PersistedEyesSwapped = false;
            PersistedManualFormat = ManualFormat.Auto;
            PersistedPreferFlat = false;

            ClearAutoDetect();
        }

        public void SetSessionProjection(int projectionCode, bool? preferFlat = null)
        {
            int proj = Math.Clamp(projectionCode, 0, 2);
            SessionProjection = proj;
            if (preferFlat.HasValue) SessionPreferFlat = preferFlat.Value;
            if (HasPersistedOverride)
            {
                PersistedProjection = proj;
                if (preferFlat.HasValue) PersistedPreferFlat = preferFlat.Value;
            }
        }

        public void SetSessionLayout(int stereoLayout, ManualFormat manualFormat, bool eyesSwapped = false)
        {
            int layout = Math.Clamp(stereoLayout, 0, 2);
            SessionLayout = layout;
            SessionManualFormat = manualFormat;
            SessionEyesSwapped = layout != 0 && eyesSwapped;
            if (HasPersistedOverride)
            {
                PersistedLayout = layout;
                PersistedManualFormat = manualFormat;
                PersistedEyesSwapped = layout != 0 && eyesSwapped;
            }
        }

        public void SetSessionPacking(StereoPacking packing)
        {
            // Adjusting Packing alone NEVER promotes persisted projection/layout/manualFormat into Session Manual.
            SessionPacking = packing;
            if (HasPersistedOverride)
                PersistedPacking = packing;
        }

        public void SetSessionEyesSwapped(bool eyesSwapped)
        {
            SessionEyesSwapped = eyesSwapped;
            if (HasPersistedOverride)
                PersistedEyesSwapped = PersistedLayout != 0 && eyesSwapped;
        }

        public void SetSessionPreferFlat(bool preferFlat)
        {
            SessionPreferFlat = preferFlat;
            if (HasPersistedOverride)
                PersistedPreferFlat = preferFlat;
        }

        public void ApplyPersistedOverride(StereoAutoDetectResult result)
        {
            if (result == null) return;
            HasPersistedOverride = true;
            PersistedProjection = Math.Clamp(result.ProjectionCode, 0, 2);
            PersistedLayout = Math.Clamp(result.StereoLayout, 0, 2);
            PersistedPacking = (StereoPacking)Math.Clamp(result.PackingCode, 0, 2);
            PersistedEyesSwapped = PersistedLayout != 0 && result.EyesSwapped;
            PersistedManualFormat = LayoutToManualFormat(PersistedLayout);
            PersistedPreferFlat = PersistedProjection == 0;
        }

        public void ApplyAutoDetect(StereoAutoDetectResult result)
        {
            if (result == null || result.SignalSource == StereoDetectSignalSource.Default)
                return;
            HasAutoDetect = true;
            AutoProjection = Math.Clamp(result.ProjectionCode, 0, 2);
            AutoLayout = Math.Clamp(result.StereoLayout, 0, 2);
            AutoPacking = (StereoPacking)Math.Clamp(result.PackingCode, 0, 2);
            AutoEyesSwapped = AutoLayout != 0 && result.EyesSwapped;
            AutoSignalSource = result.SignalSource;
        }

        public ResolvedStereoPartFormat ResolveEffective(
            int defaultProjection = 0,
            int defaultLayout = 0,
            StereoPacking defaultPacking = StereoPacking.Auto,
            bool defaultEyesSwapped = false,
            bool defaultPreferFlat = false)
        {
            if (HasPersistedOverride)
            {
                return new ResolvedStereoPartFormat
                {
                    ProjectionCode = PersistedProjection,
                    StereoLayout = PersistedLayout,
                    Packing = PersistedPacking,
                    EyesSwapped = PersistedLayout != 0 && PersistedEyesSwapped,
                    ManualFormat = PersistedManualFormat,
                    PreferFlatPreview = PersistedPreferFlat,
                    Source = StereoDetectSignalSource.Manual
                };
            }

            int proj = SessionProjection ?? (HasAutoDetect ? AutoProjection : Math.Clamp(defaultProjection, 0, 2));
            int layout = SessionLayout ?? (HasAutoDetect ? AutoLayout : Math.Clamp(defaultLayout, 0, 2));
            StereoPacking packing = SessionPacking ?? (HasAutoDetect ? AutoPacking : defaultPacking);
            bool swapped = layout != 0 && (SessionEyesSwapped ?? (HasAutoDetect ? AutoEyesSwapped : defaultEyesSwapped));
            ManualFormat manual = SessionLayout.HasValue ? SessionManualFormat : ManualFormat.Auto;
            bool preferFlat = SessionPreferFlat ?? defaultPreferFlat;

            StereoDetectSignalSource source = (SessionProjection.HasValue || SessionLayout.HasValue || SessionPacking.HasValue || SessionEyesSwapped.HasValue)
                ? StereoDetectSignalSource.Manual
                : (HasAutoDetect ? AutoSignalSource : StereoDetectSignalSource.Default);

            return new ResolvedStereoPartFormat
            {
                ProjectionCode = proj,
                StereoLayout = layout,
                Packing = packing,
                EyesSwapped = swapped,
                ManualFormat = manual,
                PreferFlatPreview = preferFlat,
                Source = source
            };
        }

        static ManualFormat LayoutToManualFormat(int layout)
        {
            if (layout == 1) return ManualFormat.Sbs;
            if (layout == 2) return ManualFormat.Ou;
            return ManualFormat.Mono;
        }
    }
}
