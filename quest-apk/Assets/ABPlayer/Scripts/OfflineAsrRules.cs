using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ABPlayer
{
    /// <summary>
    /// Supported on-device offline ASR model families for PICO Space Pro.
    /// </summary>
    public enum OfflineAsrEngineKind
    {
        SenseVoice = 0,
        Moonshine = 1
    }

    /// <summary>
    /// Lifecycle state of an on-demand offline ASR model pack.
    /// </summary>
    public enum OfflineAsrModelInstallState
    {
        NotInstalled = 0,
        Downloading = 1,
        Verifying = 2,
        Installed = 3,
        Cancelling = 4,
        Error = 5
    }

    /// <summary>
    /// Decision returned by <see cref="OfflineAsrRules.ComputeResumeAction"/> for partial model downloads.
    /// </summary>
    public enum OfflineAsrResumeAction
    {
        StartFresh = 0,
        AppendFromOffset = 1,
        RestartFromZero = 2,
        AlreadyCompleteVerify = 3,
        ResetCorruptPart = 4
    }

    /// <summary>
    /// Action taken by the lookahead ASR controller when playback state or position changes.
    /// </summary>
    public enum OfflineAsrSessionAction
    {
        None = 0,
        Continue = 1,
        PauseSuspend = 2,
        CancelAndRebuildForSeek = 3,
        CancelAndResetForSourceChange = 4
    }

    /// <summary>
    /// Real-time subtitle translation mode for offline ASR cues.
    /// </summary>
    public enum OfflineAsrTranslationMode
    {
        Off = 0,
        FreeWeb = 1,
        CustomApi = 2
    }

    /// <summary>
    /// Single file entry within an on-demand ASR model manifest.
    /// </summary>
    public sealed class OfflineAsrModelFileSpec
    {
        public string RelativePath = "";
        public string DownloadUrl = "";
        public string MirrorUrl = "";
        public long ExpectedBytes;
        public string Sha256Hex = "";

        public OfflineAsrModelFileSpec() { }

        public OfflineAsrModelFileSpec(string relativePath, string downloadUrl, string mirrorUrl, long expectedBytes, string sha256Hex)
        {
            RelativePath = relativePath ?? "";
            DownloadUrl = downloadUrl ?? "";
            MirrorUrl = mirrorUrl ?? "";
            ExpectedBytes = expectedBytes < 0L ? 0L : expectedBytes;
            Sha256Hex = (sha256Hex ?? "").Trim().ToLowerInvariant();
        }
    }

    /// <summary>
    /// Complete model pack manifest (SenseVoice / Moonshine) downloaded on demand to persistentDataPath.
    /// </summary>
    public sealed class OfflineAsrModelManifest
    {
        public string ModelId = "";
        public string DisplayName = "";
        public OfflineAsrEngineKind EngineKind = OfflineAsrEngineKind.SenseVoice;
        public string SupportedLanguages = "";
        public string Summary = "";
        public int RecommendedThreads = OfflineAsrRules.DefaultInferenceThreads;
        public List<OfflineAsrModelFileSpec> Files = new List<OfflineAsrModelFileSpec>();

        public long TotalExpectedBytes
        {
            get
            {
                long total = 0L;
                if (Files != null)
                {
                    for (int i = 0; i < Files.Count; i++)
                    {
                        if (Files[i] != null && Files[i].ExpectedBytes > 0L)
                            total += Files[i].ExpectedBytes;
                    }
                }
                return total;
            }
        }
    }

    /// <summary>
    /// Lookahead audio decode horizon window relative to current playback time.
    /// </summary>
    public readonly struct OfflineAsrLookaheadWindow
    {
        public readonly long WindowStartMs;
        public readonly long WindowEndMs;
        public readonly bool ShouldDecode;
        public readonly bool ShouldThrottle;

        public OfflineAsrLookaheadWindow(long windowStartMs, long windowEndMs, bool shouldDecode, bool shouldThrottle)
        {
            WindowStartMs = windowStartMs;
            WindowEndMs = windowEndMs;
            ShouldDecode = shouldDecode;
            ShouldThrottle = shouldThrottle;
        }
    }

    /// <summary>
    /// Parameters for deterministic energy-adaptive VAD speech segmentation.
    /// Mirrors the native C++/Java VAD state machine so host tests validate exact boundaries.
    /// </summary>
    public sealed class AsrVadConfig
    {
        public int SampleRate = 16000;
        public int FrameDurationMs = 20;
        public float MinRmsThreshold = 0.014f;
        public float NoiseFloorMultiplier = 2.6f;
        public float NoiseFloorEmaAlpha = 0.05f;
        public int OnsetHoldMs = 100;
        public int MinSpeechMs = 300;
        public int EndSilenceMs = 420;
        public int MaxUtteranceMs = 10000;
        public int PreRollMs = 180;
        public int PostRollMs = 120;
    }

    /// <summary>
    /// A single VAD-segmented utterance span in media milliseconds.
    /// </summary>
    public readonly struct AsrVadSegment
    {
        public readonly long StartMs;
        public readonly long EndMs;
        public readonly float PeakRms;
        public readonly bool ForcedSplit;

        public AsrVadSegment(long startMs, long endMs, float peakRms, bool forcedSplit)
        {
            StartMs = startMs;
            EndMs = endMs;
            PeakRms = peakRms;
            ForcedSplit = forcedSplit;
        }

        public long DurationMs => EndMs > StartMs ? EndMs - StartMs : 0L;
    }

    /// <summary>
    /// Covered time interval stored in local ASR subtitle cache for incremental &amp; replay hits.
    /// </summary>
    public readonly struct OfflineAsrTimeRange
    {
        public readonly long StartMs;
        public readonly long EndMs;

        public OfflineAsrTimeRange(long startMs, long endMs)
        {
            StartMs = startMs < 0L ? 0L : startMs;
            EndMs = endMs < StartMs ? StartMs : endMs;
        }
    }

    /// <summary>
    /// Local subtitle cache document keyed by normalized media key + model ID.
    /// </summary>
    public sealed class OfflineAsrCacheDocument
    {
        public int Version = OfflineAsrRules.CacheSchemaVersion;
        public string CacheKey = "";
        public string NormalizedMediaKey = "";
        public string ModelId = "";
        public string SourceLanguage = "";
        public string TranslationLanguage = "";
        public long DurationMs;
        public bool Complete;
        public long UpdatedAtUnixMs;
        public List<OfflineAsrTimeRange> CoveredRanges = new List<OfflineAsrTimeRange>();
        public List<ParsedSubtitleCue> Cues = new List<ParsedSubtitleCue>();
    }

    /// <summary>
    /// Metadata for bounded LRU eviction of cached ASR subtitle files.
    /// </summary>
    public readonly struct OfflineAsrCacheEntryMeta
    {
        public readonly string CacheKey;
        public readonly long SizeBytes;
        public readonly long LastModifiedUnixMs;

        public OfflineAsrCacheEntryMeta(string cacheKey, long sizeBytes, long lastModifiedUnixMs)
        {
            CacheKey = cacheKey ?? "";
            SizeBytes = sizeBytes < 0L ? 0L : sizeBytes;
            LastModifiedUnixMs = lastModifiedUnixMs;
        }
    }

    /// <summary>
    /// User configuration for optional real-time cue translation.
    /// </summary>
    public sealed class OfflineAsrTranslationConfig
    {
        public OfflineAsrTranslationMode Mode = OfflineAsrTranslationMode.Off;
        public string TargetLanguage = "zh-Hans";
        public string CustomEndpointUrl = "";
        public string CustomApiKey = "";
        public string CustomModel = "gpt-4o-mini";
        public int TimeoutMs = OfflineAsrRules.DefaultTranslationTimeoutMs;

        public OfflineAsrTranslationConfig Clone()
        {
            return new OfflineAsrTranslationConfig
            {
                Mode = Mode,
                TargetLanguage = TargetLanguage ?? "zh-Hans",
                CustomEndpointUrl = CustomEndpointUrl ?? "",
                CustomApiKey = CustomApiKey ?? "",
                CustomModel = CustomModel ?? "gpt-4o-mini",
                TimeoutMs = OfflineAsrRules.ClampTranslationTimeoutMs(TimeoutMs)
            };
        }
    }

    /// <summary>
    /// Generation &amp; seek-epoch fence that drops stale decode/ASR/translation results immediately
    /// after Seek, source switch, pause/cancel, or model switch.
    /// </summary>
    public sealed class OfflineAsrGenerationGuard
    {
        int sessionGeneration;
        int seekEpoch;
        string activeMediaKey = "";

        public int SessionGeneration => sessionGeneration;
        public int SeekEpoch => seekEpoch;
        public string ActiveMediaKey => activeMediaKey;

        public int BeginSession(string normalizedMediaKey)
        {
            sessionGeneration++;
            seekEpoch = 1;
            activeMediaKey = normalizedMediaKey ?? "";
            return sessionGeneration;
        }

        public int AdvanceSeekEpoch()
        {
            seekEpoch++;
            return seekEpoch;
        }

        public int CancelSession()
        {
            sessionGeneration++;
            seekEpoch = 0;
            activeMediaKey = "";
            return sessionGeneration;
        }

        public bool Accepts(int resultGeneration, int resultSeekEpoch, string resultMediaKey)
        {
            if (resultGeneration <= 0 || resultGeneration != sessionGeneration) return false;
            if (resultSeekEpoch <= 0 || resultSeekEpoch != seekEpoch) return false;
            if (string.IsNullOrEmpty(activeMediaKey)) return false;
            return string.Equals(activeMediaKey, resultMediaKey ?? "", StringComparison.Ordinal);
        }

        public bool AcceptsSession(int resultGeneration, string resultMediaKey)
        {
            if (resultGeneration <= 0 || resultGeneration != sessionGeneration) return false;
            if (string.IsNullOrEmpty(activeMediaKey)) return false;
            return string.Equals(activeMediaKey, resultMediaKey ?? "", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Circuit breaker protecting playback and subtitle cadence when translation network endpoints
    /// time out or fail repeatedly. Degrades smoothly to original-only subtitles.
    /// </summary>
    public sealed class OfflineAsrTranslationCircuitBreaker
    {
        public const int DefaultFailureThreshold = 3;
        public const long BaseCooldownMs = 15000L;
        public const long MaxCooldownMs = 60000L;

        readonly int failureThreshold;
        int consecutiveFailures;
        int tripCount;
        long openUntilUnixMs;

        public int ConsecutiveFailures => consecutiveFailures;
        public long OpenUntilUnixMs => openUntilUnixMs;

        public OfflineAsrTranslationCircuitBreaker(int failureThreshold = DefaultFailureThreshold)
        {
            this.failureThreshold = failureThreshold < 1 ? 1 : failureThreshold;
        }

        public bool CanAttempt(long nowUnixMs)
        {
            return nowUnixMs >= openUntilUnixMs;
        }

        public void RecordSuccess()
        {
            consecutiveFailures = 0;
            tripCount = 0;
            openUntilUnixMs = 0L;
        }

        public bool RecordFailure(long nowUnixMs)
        {
            consecutiveFailures++;
            if (consecutiveFailures < failureThreshold) return false;
            tripCount++;
            long shift = tripCount > 4 ? 4 : tripCount - 1;
            long cooldown = BaseCooldownMs << (int)shift;
            if (cooldown > MaxCooldownMs) cooldown = MaxCooldownMs;
            openUntilUnixMs = nowUnixMs + cooldown;
            consecutiveFailures = 0;
            return true;
        }

        public void Reset()
        {
            consecutiveFailures = 0;
            tripCount = 0;
            openUntilUnixMs = 0L;
        }
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1, C# 9.0) rules for PICO Space Pro on-device offline ASR:
    /// - SenseVoice / Moonshine model manifests, safe paths, resumable HTTP Range decisions, SHA-256 verification
    /// - 8-15s lookahead audio window scheduler &amp; Seek/Pause/Source-switch generation guards
    /// - Deterministic energy-adaptive VAD segmentation &amp; SenseVoice/Moonshine subtitle splitting/merging
    /// - Privacy-safe media cache keys, bounded LRU cache eviction &amp; RFC-8259 cache JSON round-trip
    /// - Real-time translation endpoint validation, payload parsing &amp; non-blocking fallback
    /// Compiled into both the Unity project and Tools/PlaybackRules.Tests.
    /// </summary>
    public static class OfflineAsrRules
    {
        public const int CacheSchemaVersion = 1;
        public const string SenseVoiceSmallModelId = "sensevoice-small-int8";
        public const string MoonshineTinyModelId = "moonshine-tiny-int8";
        public const string MoonshineBaseModelId = "moonshine-base-int8";

        // Lookahead window & PICO SM8850P XR CPU/RAM guardrails.
        public const int MinLookaheadMs = 8000;
        public const int MaxLookaheadMs = 15000;
        public const int DefaultLookaheadMs = 12000;
        public const int BackfillBehindPlaybackMs = 1500;
        public const int LookaheadWakeMarginMs = 500;
        public const int SeekBackwardThresholdMs = 800;
        public const int SeekForwardSlackMs = 2000;
        public const int DefaultInferenceThreads = 2;
        public const int MinInferenceThreads = 1;
        public const int MaxInferenceThreads = 3;
        public const int MaxQueuedUtterances = 4;
        public const int MaxUtterancePcmBytes = 10 * 16000 * 2; // 320 KB per utterance (10s @ 16kHz mono PCM16)

        // Translation guardrails.
        public const int MinTranslationTimeoutMs = 1500;
        public const int MaxTranslationTimeoutMs = 8000;
        public const int DefaultTranslationTimeoutMs = 3500;
        public const int MaxInFlightTranslations = 2;
        public const int MaxPendingTranslations = 16;

        // Subtitle cache guardrails.
        public const long MaxSubtitleCacheBytes = 32L * 1024L * 1024L;
        public const int MaxSubtitleCacheEntries = 200;
        public const long DefaultCoverageGapToleranceMs = 250L;

        const string HfBase = "https://huggingface.co/csukuangfj/";
        const string HfMirrorBase = "https://hf-mirror.com/csukuangfj/";

        static readonly OfflineAsrModelManifest[] BuiltInCatalog = BuildCatalog();

        static OfflineAsrModelManifest[] BuildCatalog()
        {
            const string svRepo = "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/";
            const string mtRepo = "sherpa-onnx-moonshine-tiny-en-int8/resolve/main/";
            const string mbRepo = "sherpa-onnx-moonshine-base-en-int8/resolve/main/";

            return new[]
            {
                new OfflineAsrModelManifest
                {
                    ModelId = SenseVoiceSmallModelId,
                    DisplayName = "SenseVoice Small (INT8)",
                    EngineKind = OfflineAsrEngineKind.SenseVoice,
                    SupportedLanguages = "中/英/日/韩/粤",
                    Summary = "多语种离线语音识别，推荐日常观影使用",
                    RecommendedThreads = DefaultInferenceThreads,
                    Files = new List<OfflineAsrModelFileSpec>
                    {
                        new OfflineAsrModelFileSpec(
                            "model.int8.onnx",
                            HfBase + svRepo + "model.int8.onnx",
                            HfMirrorBase + svRepo + "model.int8.onnx",
                            239233841L,
                            "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51"),
                        new OfflineAsrModelFileSpec(
                            "tokens.txt",
                            HfBase + svRepo + "tokens.txt",
                            HfMirrorBase + svRepo + "tokens.txt",
                            315894L,
                            "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc")
                    }
                },
                new OfflineAsrModelManifest
                {
                    ModelId = MoonshineTinyModelId,
                    DisplayName = "Moonshine Tiny (INT8)",
                    EngineKind = OfflineAsrEngineKind.Moonshine,
                    SupportedLanguages = "English",
                    Summary = "超轻量英文低延迟模型，占用小、推理快",
                    RecommendedThreads = DefaultInferenceThreads,
                    Files = new List<OfflineAsrModelFileSpec>
                    {
                        new OfflineAsrModelFileSpec(
                            "preprocess.onnx",
                            HfBase + mtRepo + "preprocess.onnx",
                            HfMirrorBase + mtRepo + "preprocess.onnx",
                            6800738L,
                            "f33addce61a143460fe753b5ee5b7db255e5140b5b779c065b94f6c83ff0bf4e"),
                        new OfflineAsrModelFileSpec(
                            "encode.int8.onnx",
                            HfBase + mtRepo + "encode.int8.onnx",
                            HfMirrorBase + mtRepo + "encode.int8.onnx",
                            18249187L,
                            "8774dfba578de027ec6595c2c654a0836434489bc963a0db124a7f181f571acb"),
                        new OfflineAsrModelFileSpec(
                            "uncached_decode.int8.onnx",
                            HfBase + mtRepo + "uncached_decode.int8.onnx",
                            HfMirrorBase + mtRepo + "uncached_decode.int8.onnx",
                            53216096L,
                            "216737000dd5881a17aa043f6bbd286add33e4c3b0ae257153e2ec15438bdc41"),
                        new OfflineAsrModelFileSpec(
                            "cached_decode.int8.onnx",
                            HfBase + mtRepo + "cached_decode.int8.onnx",
                            HfMirrorBase + mtRepo + "cached_decode.int8.onnx",
                            45264830L,
                            "2aff28bba6a03d8dcf5c9feac45462629bae37317442299f28115ad09da773f6"),
                        new OfflineAsrModelFileSpec(
                            "tokens.txt",
                            HfBase + mtRepo + "tokens.txt",
                            HfMirrorBase + mtRepo + "tokens.txt",
                            436688L,
                            "1165c2aeb9f72f457a83be2d459a09054f27490acd9b41bd43794dfd25e296ea")
                    }
                },
                new OfflineAsrModelManifest
                {
                    ModelId = MoonshineBaseModelId,
                    DisplayName = "Moonshine Base (INT8)",
                    EngineKind = OfflineAsrEngineKind.Moonshine,
                    SupportedLanguages = "English",
                    Summary = "均衡精度英文离线模型，适合长篇访谈与电影",
                    RecommendedThreads = DefaultInferenceThreads,
                    Files = new List<OfflineAsrModelFileSpec>
                    {
                        new OfflineAsrModelFileSpec(
                            "preprocess.onnx",
                            HfBase + mbRepo + "preprocess.onnx",
                            HfMirrorBase + mbRepo + "preprocess.onnx",
                            14077290L,
                            "ffa630d395c5ccf76f5d4954be5b882df76aaf6491519ec01fd82ea7a3819fb2"),
                        new OfflineAsrModelFileSpec(
                            "encode.int8.onnx",
                            HfBase + mbRepo + "encode.int8.onnx",
                            HfMirrorBase + mbRepo + "encode.int8.onnx",
                            50311494L,
                            "7e38770f776f2e5583a53b052936005df2ba5c833d7e09c2a5fd796b94bf73e2"),
                        new OfflineAsrModelFileSpec(
                            "uncached_decode.int8.onnx",
                            HfBase + mbRepo + "uncached_decode.int8.onnx",
                            HfMirrorBase + mbRepo + "uncached_decode.int8.onnx",
                            122120451L,
                            "c01f4b35093bcac20d352d23a75a539e772964579f9d024a90e5e6f09cae9987"),
                        new OfflineAsrModelFileSpec(
                            "cached_decode.int8.onnx",
                            HfBase + mbRepo + "cached_decode.int8.onnx",
                            HfMirrorBase + mbRepo + "cached_decode.int8.onnx",
                            99983837L,
                            "2db74e51cedf64a8b1be3c8192e0bb5e4923af0e90bd9e87f8e8771873f8ea03"),
                        new OfflineAsrModelFileSpec(
                            "tokens.txt",
                            HfBase + mbRepo + "tokens.txt",
                            HfMirrorBase + mbRepo + "tokens.txt",
                            436688L,
                            "1165c2aeb9f72f457a83be2d459a09054f27490acd9b41bd43794dfd25e296ea")
                    }
                }
            };
        }

        public static IReadOnlyList<OfflineAsrModelManifest> GetBuiltInModels()
        {
            return BuiltInCatalog;
        }

        public static OfflineAsrModelManifest FindModel(string modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return null;
            string trimmed = modelId.Trim();
            for (int i = 0; i < BuiltInCatalog.Length; i++)
            {
                if (string.Equals(BuiltInCatalog[i].ModelId, trimmed, StringComparison.OrdinalIgnoreCase))
                    return BuiltInCatalog[i];
            }
            return null;
        }

        public static string RecommendDefaultModelId(string languageHint)
        {
            string lang = (languageHint ?? "").Trim().ToLowerInvariant();
            if (lang == "en" || lang.StartsWith("en-", StringComparison.Ordinal))
                return MoonshineTinyModelId;
            return SenseVoiceSmallModelId;
        }

        // ==================== Model Security, SHA-256 & Resume Rules ====================

        public static bool IsSafeRelativePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return false;
            if (relativePath.IndexOf('\0') >= 0 || relativePath.IndexOf('\\') >= 0 || relativePath.IndexOf(':') >= 0)
                return false;
            if (relativePath[0] == '/' || relativePath.EndsWith("/", StringComparison.Ordinal))
                return false;

            string[] parts = relativePath.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part == "." || part == "..")
                    return false;
            }
            return true;
        }

        public static bool IsValidSha256Hex(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return false;
            string trimmed = hex.Trim();
            if (trimmed.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = trimmed[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        public static bool VerifySha256Hex(string actualHex, string expectedHex)
        {
            if (!IsValidSha256Hex(actualHex) || !IsValidSha256Hex(expectedHex)) return false;
            string a = actualHex.Trim().ToLowerInvariant();
            string b = expectedHex.Trim().ToLowerInvariant();
            int diff = 0;
            for (int i = 0; i < 64; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static string ComputeSha256Hex(byte[] data)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(data ?? Array.Empty<byte>());
            return BytesToLowerHex(hash);
        }

        public static string ComputeSha256Hex(Stream stream)
        {
            if (stream == null) return "";
            using var sha = SHA256.Create();
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                sha.TransformBlock(buffer, 0, read, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BytesToLowerHex(sha.Hash);
        }

        public static bool ValidateManifest(OfflineAsrModelManifest manifest, out string error)
        {
            error = "";
            if (manifest == null) { error = "manifest is null"; return false; }
            if (string.IsNullOrWhiteSpace(manifest.ModelId) || !IsSafeRelativePath(manifest.ModelId))
            {
                error = "invalid modelId";
                return false;
            }
            if (manifest.Files == null || manifest.Files.Count == 0)
            {
                error = "manifest has no files";
                return false;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < manifest.Files.Count; i++)
            {
                var file = manifest.Files[i];
                if (file == null) { error = "null file spec"; return false; }
                if (!IsSafeRelativePath(file.RelativePath))
                {
                    error = "unsafe relative path: " + file.RelativePath;
                    return false;
                }
                if (!seen.Add(file.RelativePath))
                {
                    error = "duplicate file path: " + file.RelativePath;
                    return false;
                }
                if (!IsHttpOrHttpsUrl(file.DownloadUrl))
                {
                    error = "invalid download URL for " + file.RelativePath;
                    return false;
                }
                if (!string.IsNullOrWhiteSpace(file.MirrorUrl) && !IsHttpOrHttpsUrl(file.MirrorUrl))
                {
                    error = "invalid mirror URL for " + file.RelativePath;
                    return false;
                }
                if (file.ExpectedBytes <= 0L)
                {
                    error = "expected bytes must be positive for " + file.RelativePath;
                    return false;
                }
                if (!IsValidSha256Hex(file.Sha256Hex))
                {
                    error = "missing or invalid SHA-256 for " + file.RelativePath;
                    return false;
                }
            }
            return true;
        }

        public static OfflineAsrResumeAction ComputeResumeAction(
            long existingPartBytes,
            long expectedBytes,
            int httpStatusCode,
            bool requestedRange)
        {
            if (existingPartBytes < 0L)
                return OfflineAsrResumeAction.ResetCorruptPart;
            if (expectedBytes > 0L && existingPartBytes > expectedBytes)
                return OfflineAsrResumeAction.ResetCorruptPart;
            if (expectedBytes > 0L && existingPartBytes == expectedBytes)
                return OfflineAsrResumeAction.AlreadyCompleteVerify;
            if (existingPartBytes == 0L)
                return OfflineAsrResumeAction.StartFresh;
            if (requestedRange)
            {
                if (httpStatusCode == 206)
                    return OfflineAsrResumeAction.AppendFromOffset;
                if (httpStatusCode == 200)
                    return OfflineAsrResumeAction.RestartFromZero;
                if (httpStatusCode == 416)
                    return OfflineAsrResumeAction.ResetCorruptPart;
            }
            return OfflineAsrResumeAction.RestartFromZero;
        }

        public static float ComputeAggregateProgress01(long downloadedBytes, long totalBytes)
        {
            if (totalBytes <= 0L || downloadedBytes <= 0L) return 0f;
            if (downloadedBytes >= totalBytes) return 1f;
            return (float)((double)downloadedBytes / (double)totalBytes);
        }

        public static string FormatByteSize(long bytes)
        {
            if (bytes <= 0L) return "0 B";
            if (bytes < 1024L) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024.0) return kb.ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024.0) return mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            double gb = mb / 1024.0;
            return gb.ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        }

        // ==================== Lookahead Window & Seek / Pause Rules ====================

        public static int ClampLookaheadMs(int lookaheadMs)
        {
            if (lookaheadMs < MinLookaheadMs) return MinLookaheadMs;
            if (lookaheadMs > MaxLookaheadMs) return MaxLookaheadMs;
            return lookaheadMs;
        }

        public static int ClampInferenceThreads(int threads)
        {
            if (threads < MinInferenceThreads) return MinInferenceThreads;
            if (threads > MaxInferenceThreads) return MaxInferenceThreads;
            return threads;
        }

        public readonly struct OfflineAsrRuntimeBudget
        {
            public readonly int Threads;
            public readonly int LookaheadMs;
            public readonly bool ShouldPauseLookahead;
            public readonly string DowngradeNote;

            public OfflineAsrRuntimeBudget(int threads, int lookaheadMs, bool shouldPauseLookahead, string downgradeNote)
            {
                Threads = threads;
                LookaheadMs = lookaheadMs;
                ShouldPauseLookahead = shouldPauseLookahead;
                DowngradeNote = downgradeNote ?? "";
            }
        }

        /// <summary>
        /// Resolves CPU thread count, lookahead horizon, and pause guard for the active XR headset tier.
        /// Quest 3 / Quest 3S (XR2 Gen 2) run CPU ZipDepth 2D->3D and share thermal headroom with VFI/4K60:
        /// cap normal playback at 2 threads, step down to 1 thread + 8s lookahead under 3D/VFI/thermal/4K60,
        /// and pause live lookahead when CPU 2D->3D and thermal throttling overlap so playback stays smooth.
        /// </summary>
        public static OfflineAsrRuntimeBudget ResolveAdaptiveBudget(
            bool isPicoSpacePro,
            bool isQuest2OrLower,
            int modelRecommendedThreads,
            int requestedLookaheadMs,
            bool onDevice3DActive,
            bool onDeviceVfiActive,
            bool thermalThrottled,
            bool highLoad4k60)
        {
            int baseThreads = ClampInferenceThreads(modelRecommendedThreads);
            int baseLookahead = ClampLookaheadMs(requestedLookaheadMs);

            if (isPicoSpacePro)
            {
                int t = thermalThrottled ? 1 : baseThreads;
                return new OfflineAsrRuntimeBudget(t, baseLookahead, false, thermalThrottled ? "温控降载" : "");
            }

            if (isQuest2OrLower)
            {
                bool pause = onDevice3DActive || thermalThrottled;
                string note = pause
                    ? (onDevice3DActive ? "3D 模式下暂停离线转写" : "温控暂停离线转写")
                    : "低功耗单线程";
                return new OfflineAsrRuntimeBudget(1, MinLookaheadMs, pause, note);
            }

            // Quest 3 / Quest 3S / High-Tier XR: cap at 2 threads max, 12s lookahead max.
            int maxThreads = Math.Min(2, baseThreads);
            int maxLookahead = Math.Min(DefaultLookaheadMs, baseLookahead);
            if (onDevice3DActive && thermalThrottled)
                return new OfflineAsrRuntimeBudget(1, MinLookaheadMs, true, "3D+温控暂停离线转写");
            if (onDevice3DActive)
                return new OfflineAsrRuntimeBudget(1, MinLookaheadMs, false, "3D 降载单线程");
            if (thermalThrottled)
                return new OfflineAsrRuntimeBudget(1, MinLookaheadMs, false, "温控降载单线程");
            if (onDeviceVfiActive)
                return new OfflineAsrRuntimeBudget(1, MinLookaheadMs, false, "补帧降载单线程");
            if (highLoad4k60)
                return new OfflineAsrRuntimeBudget(1, MinLookaheadMs, false, "4K高帧降载单线程");
            return new OfflineAsrRuntimeBudget(maxThreads, maxLookahead, false, "");
        }

        public static OfflineAsrLookaheadWindow ComputeLookaheadWindow(
            long playbackMs,
            long durationMs,
            int lookaheadMs,
            long decodedUpToMs,
            bool isPlaying,
            bool isPaused)
        {
            long safePlayback = playbackMs < 0L ? 0L : playbackMs;
            int clampedAhead = ClampLookaheadMs(lookaheadMs);

            if (isPaused || !isPlaying)
                return new OfflineAsrLookaheadWindow(safePlayback, safePlayback, shouldDecode: false, shouldThrottle: true);

            long rawTargetEnd = safePlayback + clampedAhead;
            bool horizonReachesDuration = durationMs > 0L && rawTargetEnd >= durationMs;
            long targetEnd = horizonReachesDuration ? durationMs : rawTargetEnd;

            if (durationMs > 0L && decodedUpToMs >= durationMs)
                return new OfflineAsrLookaheadWindow(durationMs, durationMs, shouldDecode: false, shouldThrottle: true);

            long startMs = decodedUpToMs >= 0L
                ? decodedUpToMs
                : Math.Max(0L, safePlayback - BackfillBehindPlaybackMs);

            // Once within lookahead of EOF, do not throttle inside the last 500ms so EOS always flushes (P1-02).
            if (startMs >= targetEnd || (!horizonReachesDuration && decodedUpToMs >= 0L && targetEnd - decodedUpToMs <= LookaheadWakeMarginMs))
                return new OfflineAsrLookaheadWindow(startMs, targetEnd, shouldDecode: false, shouldThrottle: true);

            return new OfflineAsrLookaheadWindow(startMs, targetEnd, shouldDecode: true, shouldThrottle: false);
        }

        public static OfflineAsrSessionAction EvaluatePlaybackTransition(
            bool sourceChanged,
            bool explicitSeek,
            long lastPlaybackMs,
            long currentPlaybackMs,
            int lookaheadMs,
            bool wasPlaying,
            bool isPlaying)
        {
            if (sourceChanged)
                return OfflineAsrSessionAction.CancelAndResetForSourceChange;

            int clampedAhead = ClampLookaheadMs(lookaheadMs);
            if (explicitSeek)
                return OfflineAsrSessionAction.CancelAndRebuildForSeek;

            if (lastPlaybackMs >= 0L && currentPlaybackMs >= 0L)
            {
                if (currentPlaybackMs < lastPlaybackMs - SeekBackwardThresholdMs)
                    return OfflineAsrSessionAction.CancelAndRebuildForSeek;
                if (currentPlaybackMs > lastPlaybackMs + clampedAhead + SeekForwardSlackMs)
                    return OfflineAsrSessionAction.CancelAndRebuildForSeek;
            }

            if (!isPlaying)
                return wasPlaying ? OfflineAsrSessionAction.PauseSuspend : OfflineAsrSessionAction.None;

            return OfflineAsrSessionAction.Continue;
        }

        public static bool ShouldAcceptCue(
            OfflineAsrGenerationGuard guard,
            int resultGeneration,
            int resultSeekEpoch,
            string resultMediaKey,
            long startMs,
            long endMs,
            string text)
        {
            if (guard == null || !guard.Accepts(resultGeneration, resultSeekEpoch, resultMediaKey))
                return false;
            if (startMs < 0L || endMs <= startMs)
                return false;
            return !string.IsNullOrWhiteSpace(text);
        }

        // ==================== VAD Utterance Segmentation ====================

        public static List<AsrVadSegment> SegmentSpeechFrames(
            IReadOnlyList<float> frameRmsLevels,
            long streamStartMs,
            AsrVadConfig config = null,
            bool flushEndOfStream = true)
        {
            var segments = new List<AsrVadSegment>();
            if (frameRmsLevels == null || frameRmsLevels.Count == 0)
                return segments;

            AsrVadConfig cfg = config ?? new AsrVadConfig();
            int frameMs = cfg.FrameDurationMs > 0 ? cfg.FrameDurationMs : 20;
            float minThresh = cfg.MinRmsThreshold > 0f ? cfg.MinRmsThreshold : 0.014f;
            float floorMult = cfg.NoiseFloorMultiplier > 1f ? cfg.NoiseFloorMultiplier : 2.6f;
            float emaAlpha = cfg.NoiseFloorEmaAlpha > 0f && cfg.NoiseFloorEmaAlpha < 1f ? cfg.NoiseFloorEmaAlpha : 0.05f;
            int onsetFrames = Math.Max(1, (cfg.OnsetHoldMs + frameMs - 1) / frameMs);
            int minSpeechFrames = Math.Max(1, (cfg.MinSpeechMs + frameMs - 1) / frameMs);
            int endSilenceFrames = Math.Max(1, (cfg.EndSilenceMs + frameMs - 1) / frameMs);
            int maxUtteranceFrames = Math.Max(minSpeechFrames + 1, cfg.MaxUtteranceMs / frameMs);
            long preRollMs = Math.Max(0L, cfg.PreRollMs);
            long postRollMs = Math.Max(0L, cfg.PostRollMs);
            long baseMs = streamStartMs < 0L ? 0L : streamStartMs;

            float noiseFloor = minThresh * 0.35f;
            bool inSpeech = false;
            int speechStartFrame = 0;
            int lastSpeechFrame = 0;
            int onsetRun = 0;
            int silenceRun = 0;
            float peakRms = 0f;

            for (int i = 0; i < frameRmsLevels.Count; i++)
            {
                float rms = frameRmsLevels[i];
                if (float.IsNaN(rms) || float.IsInfinity(rms) || rms < 0f) rms = 0f;

                float threshold = Math.Max(minThresh, noiseFloor * floorMult);
                bool isVoice = rms >= threshold;

                if (!inSpeech)
                {
                    if (isVoice)
                    {
                        if (onsetRun == 0) speechStartFrame = i;
                        onsetRun++;
                        if (rms > peakRms) peakRms = rms;
                        if (onsetRun >= onsetFrames)
                        {
                            inSpeech = true;
                            lastSpeechFrame = i;
                            silenceRun = 0;
                        }
                    }
                    else
                    {
                        onsetRun = 0;
                        peakRms = 0f;
                        noiseFloor = noiseFloor * (1f - emaAlpha) + rms * emaAlpha;
                    }
                }
                else
                {
                    if (isVoice)
                    {
                        lastSpeechFrame = i;
                        silenceRun = 0;
                        if (rms > peakRms) peakRms = rms;
                    }
                    else
                    {
                        silenceRun++;
                    }

                    int speechSpanFrames = i - speechStartFrame + 1;
                    if (silenceRun >= endSilenceFrames)
                    {
                        int activeFrames = lastSpeechFrame - speechStartFrame + 1;
                        if (activeFrames >= minSpeechFrames)
                        {
                            long segStart = Math.Max(baseMs, baseMs + (long)speechStartFrame * frameMs - preRollMs);
                            long segEnd = baseMs + (long)(lastSpeechFrame + 1) * frameMs + postRollMs;
                            segments.Add(new AsrVadSegment(segStart, segEnd, peakRms, forcedSplit: false));
                        }
                        inSpeech = false;
                        onsetRun = 0;
                        silenceRun = 0;
                        peakRms = 0f;
                    }
                    else if (speechSpanFrames >= maxUtteranceFrames)
                    {
                        // Search tail 25% of utterance for lowest-energy split frame so words aren't cut mid-syllable.
                        int searchFrom = Math.Max(speechStartFrame + minSpeechFrames, i - Math.Max(1, maxUtteranceFrames / 4));
                        int splitFrame = i;
                        float minEnergy = float.MaxValue;
                        for (int k = searchFrom; k <= i; k++)
                        {
                            float e = frameRmsLevels[k];
                            if (float.IsNaN(e) || float.IsInfinity(e) || e < 0f) e = 0f;
                            if (e < minEnergy)
                            {
                                minEnergy = e;
                                splitFrame = k;
                            }
                        }

                        long segStart = Math.Max(baseMs, baseMs + (long)speechStartFrame * frameMs - preRollMs);
                        long segEnd = baseMs + (long)(splitFrame + 1) * frameMs;
                        if (segEnd > segStart)
                            segments.Add(new AsrVadSegment(segStart, segEnd, peakRms, forcedSplit: true));

                        // Continue seamlessly from splitFrame + 1 if energy remains voiced.
                        speechStartFrame = splitFrame + 1;
                        lastSpeechFrame = Math.Max(speechStartFrame, i);
                        silenceRun = 0;
                        peakRms = rms;
                        if (speechStartFrame > i)
                        {
                            inSpeech = false;
                            onsetRun = 0;
                            peakRms = 0f;
                        }
                    }
                }
            }

            if (flushEndOfStream && inSpeech)
            {
                int activeFrames = lastSpeechFrame - speechStartFrame + 1;
                if (activeFrames >= minSpeechFrames)
                {
                    long segStart = Math.Max(baseMs, baseMs + (long)speechStartFrame * frameMs - preRollMs);
                    long segEnd = baseMs + (long)(lastSpeechFrame + 1) * frameMs + postRollMs;
                    segments.Add(new AsrVadSegment(segStart, segEnd, peakRms, forcedSplit: false));
                }
            }

            return segments;
        }

        // ==================== Transcript Cleaning & Subtitle Cue Splitting ====================

        public static string SanitizeAsrTranscript(string rawText, out string detectedLanguage)
        {
            detectedLanguage = "";
            if (string.IsNullOrWhiteSpace(rawText)) return "";

            var sb = new StringBuilder(rawText.Length);
            bool sawNoSpeech = false;
            int i = 0;

            // Strip orphaned leading SenseVoice tag remnants from legacy pipe-split caches (e.g. "en|>|", "zh|>|", "|>|").
            while (i < rawText.Length && char.IsWhiteSpace(rawText[i])) i++;
            while (i < rawText.Length)
            {
                if (i + 2 < rawText.Length && rawText[i] == '|' && rawText[i + 1] == '>' && rawText[i + 2] == '|')
                {
                    i += 3;
                    continue;
                }
                int closePipe = rawText.IndexOf("|>|", i, StringComparison.Ordinal);
                if (closePipe > i && closePipe - i <= 16)
                {
                    bool validTokenChars = true;
                    for (int k = i; k < closePipe; k++)
                    {
                        char ch = rawText[k];
                        if (!((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || ch == '_' || ch == '-'))
                        {
                            validTokenChars = false;
                            break;
                        }
                    }
                    if (validTokenChars)
                    {
                        string token = rawText.Substring(i, closePipe - i).Trim().ToLowerInvariant();
                        if (token == "nospeech") sawNoSpeech = true;
                        else if (string.IsNullOrEmpty(detectedLanguage) &&
                                 (token == "zh" || token == "en" || token == "ja" || token == "ko" || token == "yue"))
                            detectedLanguage = token;
                        i = closePipe + 3;
                        continue;
                    }
                }
                break;
            }

            while (i < rawText.Length)
            {
                if (rawText[i] == '<' && i + 1 < rawText.Length && rawText[i + 1] == '|')
                {
                    int close = rawText.IndexOf("|>", i + 2, StringComparison.Ordinal);
                    if (close > i + 2)
                    {
                        string token = rawText.Substring(i + 2, close - (i + 2)).Trim().ToLowerInvariant();
                        if (token == "nospeech")
                        {
                            sawNoSpeech = true;
                        }
                        else if (string.IsNullOrEmpty(detectedLanguage) &&
                                 (token == "zh" || token == "en" || token == "ja" || token == "ko" || token == "yue"))
                        {
                            detectedLanguage = token;
                        }
                        i = close + 2;
                        continue;
                    }
                }
                sb.Append(rawText[i]);
                i++;
            }

            if (sawNoSpeech) return "";
            string cleaned = CollapseWhitespace(sb.ToString());
            return IsOnlyPunctuation(cleaned) ? "" : cleaned;
        }

        public static List<ParsedSubtitleCue> SplitUtteranceToSubtitleCues(
            string rawText,
            long startMs,
            long endMs,
            int maxCjkUnits = 38,
            long maxCueDurationMs = 6000L)
        {
            var result = new List<ParsedSubtitleCue>();
            string text = SanitizeAsrTranscript(rawText, out _);
            if (text.Length == 0 || endMs <= startMs || startMs < 0L)
                return result;

            int unitLimit = maxCjkUnits < 10 ? 10 : maxCjkUnits;
            long durLimit = maxCueDurationMs < 1500L ? 1500L : maxCueDurationMs;
            double totalUnits = MeasureDisplayUnits(text);
            long totalDur = endMs - startMs;

            if (totalUnits <= unitLimit && totalDur <= durLimit)
            {
                result.Add(new ParsedSubtitleCue
                {
                    Ordinal = 1,
                    Id = "asr-" + startMs.ToString(CultureInfo.InvariantCulture),
                    StartMs = startMs,
                    EndMs = endMs,
                    Text = text,
                    Translation = ""
                });
                return result;
            }

            int minPartsByLen = (int)Math.Ceiling(totalUnits / unitLimit);
            int minPartsByDur = (int)Math.Ceiling((double)totalDur / durLimit);
            int targetParts = Math.Max(2, Math.Max(minPartsByLen, minPartsByDur));
            double targetUnitsPerPart = totalUnits / targetParts;

            var chunks = SplitTextAtNaturalBoundaries(text, targetUnitsPerPart, unitLimit);
            if (chunks.Count == 0) return result;

            double sumWeights = 0.0;
            var weights = new double[chunks.Count];
            for (int i = 0; i < chunks.Count; i++)
            {
                weights[i] = Math.Max(1.0, MeasureDisplayUnits(chunks[i]));
                sumWeights += weights[i];
            }

            long cursor = startMs;
            for (int i = 0; i < chunks.Count; i++)
            {
                long nextEnd;
                if (i == chunks.Count - 1)
                {
                    nextEnd = endMs;
                }
                else
                {
                    long slice = (long)Math.Round(totalDur * (weights[i] / sumWeights));
                    if (slice < 250L) slice = 250L;
                    nextEnd = cursor + slice;
                    if (nextEnd >= endMs) nextEnd = Math.Max(cursor + 1L, endMs - 1L);
                }

                if (nextEnd > cursor)
                {
                    result.Add(new ParsedSubtitleCue
                    {
                        Ordinal = result.Count + 1,
                        Id = "asr-" + cursor.ToString(CultureInfo.InvariantCulture) + "-" + i.ToString(CultureInfo.InvariantCulture),
                        StartMs = cursor,
                        EndMs = nextEnd,
                        Text = chunks[i],
                        Translation = ""
                    });
                    cursor = nextEnd;
                }
            }
            return result;
        }

        public static List<ParsedSubtitleCue> MergeIncrementalCues(
            IReadOnlyList<ParsedSubtitleCue> existing,
            IReadOnlyList<ParsedSubtitleCue> incoming)
        {
            var merged = new List<ParsedSubtitleCue>();
            var idToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            long maxDurMs = 0L;

            if (existing != null && existing.Count > 0)
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    var c = existing[i];
                    if (c == null || c.EndMs <= c.StartMs || string.IsNullOrWhiteSpace(c.Text)) continue;
                    var clone = CloneCue(c);
                    long dur = clone.EndMs - clone.StartMs;
                    if (dur > maxDurMs) maxDurMs = dur;
                    merged.Add(clone);
                }
                bool sorted = true;
                for (int i = 1; i < merged.Count; i++)
                {
                    int cmp = merged[i - 1].StartMs.CompareTo(merged[i].StartMs);
                    if (cmp > 0 || (cmp == 0 && merged[i - 1].EndMs > merged[i].EndMs))
                    {
                        sorted = false;
                        break;
                    }
                }
                if (!sorted)
                {
                    merged.Sort((a, b) =>
                    {
                        int cmp = a.StartMs.CompareTo(b.StartMs);
                        return cmp != 0 ? cmp : a.EndMs.CompareTo(b.EndMs);
                    });
                }
                for (int i = 0; i < merged.Count; i++)
                {
                    if (!string.IsNullOrEmpty(merged[i].Id) && !idToIndex.ContainsKey(merged[i].Id))
                        idToIndex[merged[i].Id] = i;
                }
            }

            if (incoming != null && incoming.Count > 0)
            {
                // Fast O(n log n) sorted sweep when loading/merging batches (e.g. 4,000-cue cache hydrate).
                if (merged.Count == 0)
                {
                    var valid = new List<(ParsedSubtitleCue Cue, int Order)>(incoming.Count);
                    for (int i = 0; i < incoming.Count; i++)
                    {
                        var inc = incoming[i];
                        if (inc == null || inc.EndMs <= inc.StartMs || string.IsNullOrWhiteSpace(inc.Text)) continue;
                        valid.Add((inc, i));
                    }
                    valid.Sort((a, b) =>
                    {
                        int cmp = a.Cue.StartMs.CompareTo(b.Cue.StartMs);
                        if (cmp != 0) return cmp;
                        cmp = a.Cue.EndMs.CompareTo(b.Cue.EndMs);
                        return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
                    });
                    bool needsResort = false;
                    for (int i = 0; i < valid.Count; i++)
                    {
                        var inc = valid[i].Cue;
                        int matchIdx = -1;
                        if (!string.IsNullOrEmpty(inc.Id) && idToIndex.TryGetValue(inc.Id, out int idHit))
                        {
                            matchIdx = idHit;
                        }
                        else
                        {
                            long minStart = inc.StartMs - maxDurMs - 350L;
                            for (int j = merged.Count - 1; j >= 0; j--)
                            {
                                var cur = merged[j];
                                if (cur.StartMs < minStart) break;
                                if (IsMatchingIncrementalCue(cur, inc))
                                {
                                    matchIdx = j;
                                    break;
                                }
                            }
                        }
                        if (matchIdx >= 0)
                        {
                            var prev = merged[matchIdx];
                            var updated = BuildMergedCue(prev, inc);
                            if (updated.StartMs != prev.StartMs || updated.EndMs != prev.EndMs) needsResort = true;
                            merged[matchIdx] = updated;
                            long dur = updated.EndMs - updated.StartMs;
                            if (dur > maxDurMs) maxDurMs = dur;
                            if (!string.IsNullOrEmpty(updated.Id)) idToIndex[updated.Id] = matchIdx;
                        }
                        else
                        {
                            var added = CloneCue(inc);
                            added.Text = added.Text.Trim();
                            long dur = added.EndMs - added.StartMs;
                            if (dur > maxDurMs) maxDurMs = dur;
                            int idx = merged.Count;
                            merged.Add(added);
                            if (!string.IsNullOrEmpty(added.Id) && !idToIndex.ContainsKey(added.Id))
                                idToIndex[added.Id] = idx;
                        }
                    }
                    if (needsResort)
                    {
                        merged.Sort((a, b) =>
                        {
                            int cmp = a.StartMs.CompareTo(b.StartMs);
                            return cmp != 0 ? cmp : a.EndMs.CompareTo(b.EndMs);
                        });
                    }
                    for (int i = 0; i < merged.Count; i++)
                        merged[i].Ordinal = i + 1;
                    return merged;
                }

                // Live incremental merge into sorted existing cues: O(log n) window search + O(1) ID lookup.
                int sortedPrefixLen = merged.Count;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    if (inc == null || inc.EndMs <= inc.StartMs || string.IsNullOrWhiteSpace(inc.Text)) continue;

                    int matchIdx = -1;
                    if (!string.IsNullOrEmpty(inc.Id) && idToIndex.TryGetValue(inc.Id, out int idHit))
                    {
                        matchIdx = idHit;
                    }
                    else
                    {
                        long searchFloor = inc.StartMs - maxDurMs - 350L;
                        long searchCeil = inc.EndMs + 350L;
                        int lo = 0, hi = sortedPrefixLen;
                        while (lo < hi)
                        {
                            int mid = lo + ((hi - lo) >> 1);
                            if (merged[mid].StartMs < searchFloor) lo = mid + 1;
                            else hi = mid;
                        }
                        for (int j = lo; j < sortedPrefixLen; j++)
                        {
                            var cur = merged[j];
                            if (cur.StartMs > searchCeil) break;
                            if (IsMatchingIncrementalCue(cur, inc))
                            {
                                matchIdx = j;
                                break;
                            }
                        }
                        if (matchIdx < 0)
                        {
                            for (int j = sortedPrefixLen; j < merged.Count; j++)
                            {
                                if (IsMatchingIncrementalCue(merged[j], inc))
                                {
                                    matchIdx = j;
                                    break;
                                }
                            }
                        }
                    }

                    if (matchIdx >= 0)
                    {
                        var updated = BuildMergedCue(merged[matchIdx], inc);
                        merged[matchIdx] = updated;
                        long dur = updated.EndMs - updated.StartMs;
                        if (dur > maxDurMs) maxDurMs = dur;
                        if (!string.IsNullOrEmpty(updated.Id)) idToIndex[updated.Id] = matchIdx;
                    }
                    else
                    {
                        var added = CloneCue(inc);
                        long dur = added.EndMs - added.StartMs;
                        if (dur > maxDurMs) maxDurMs = dur;
                        int idx = merged.Count;
                        merged.Add(added);
                        if (!string.IsNullOrEmpty(added.Id) && !idToIndex.ContainsKey(added.Id))
                            idToIndex[added.Id] = idx;
                    }
                }
            }

            merged.Sort((a, b) =>
            {
                int cmp = a.StartMs.CompareTo(b.StartMs);
                return cmp != 0 ? cmp : a.EndMs.CompareTo(b.EndMs);
            });
            for (int i = 0; i < merged.Count; i++)
                merged[i].Ordinal = i + 1;
            return merged;
        }

        static bool IsMatchingIncrementalCue(ParsedSubtitleCue cur, ParsedSubtitleCue inc)
        {
            if (!string.IsNullOrEmpty(cur.Id) && string.Equals(cur.Id, inc.Id, StringComparison.Ordinal))
                return true;
            long overlapStart = Math.Max(cur.StartMs, inc.StartMs);
            long overlapEnd = Math.Min(cur.EndMs, inc.EndMs);
            long overlap = overlapEnd - overlapStart;
            if (overlap <= 0L) return false;
            long minDur = Math.Min(cur.EndMs - cur.StartMs, inc.EndMs - inc.StartMs);
            if (minDur <= 0L || overlap * 10L < minDur * 6L) return false;
            bool sameSpan = Math.Abs(cur.StartMs - inc.StartMs) <= 350L && Math.Abs(cur.EndMs - inc.EndMs) <= 350L;
            return sameSpan || string.Equals(cur.Text.Trim(), inc.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        static ParsedSubtitleCue BuildMergedCue(ParsedSubtitleCue cur, ParsedSubtitleCue inc)
        {
            string trimmedInc = inc.Text.Trim();
            string preservedTrans = !string.IsNullOrEmpty(inc.Translation)
                ? inc.Translation
                : (string.Equals(cur.Text.Trim(), trimmedInc, StringComparison.Ordinal) ? cur.Translation : "");
            return new ParsedSubtitleCue
            {
                Id = !string.IsNullOrEmpty(inc.Id) ? inc.Id : cur.Id,
                StartMs = inc.StartMs,
                EndMs = inc.EndMs,
                Text = trimmedInc,
                Translation = preservedTrans ?? ""
            };
        }

        // ==================== Cache Key, Coverage & JSON Persistence ====================

        /// <summary>
        /// Normalizes a media key for offline ASR caching: preserves structured keys via Phase 1's
        /// <see cref="PerVideoSettingsRules.NormalizeMediaKey"/>, and for raw HTTP(S) URLs retains
        /// canonical non-secret identity query parameters (e.g. id, v, cid, p) while stripping secret
        /// or expiring query parameters (token, sig, expires, auth, cookie, etc.) so distinct videos
        /// sharing a path never collide and credentials never touch disk (P1-07).
        /// </summary>
        public static string NormalizeMediaKeyForAsrCache(string rawMediaKey)
        {
            string trimmed = (rawMediaKey ?? "").Trim();
            if (trimmed.Length == 0) return "";

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri uri) &&
                (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                string port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
                // Preserve path and query value case (e.g. ?v=AbC vs ?v=abc) while normalizing scheme & host (P1-07).
                string baseUrl = uri.Scheme.ToLowerInvariant() + "://" + uri.Host.ToLowerInvariant() + port + uri.AbsolutePath;
                string keptQuery = ExtractCanonicalIdentityQuery(uri.Query);
                string canonical = keptQuery.Length > 0 ? baseUrl + "?" + keptQuery : baseUrl;
                return "m:" + ComputeSha256Hex(Encoding.UTF8.GetBytes(canonical)).Substring(0, 24);
            }

            return PerVideoSettingsRules.NormalizeMediaKey(trimmed);
        }

        public static string BuildMediaCacheKey(string rawMediaKey, string modelId, string languageHint = "auto")
        {
            string normMedia = NormalizeMediaKeyForAsrCache(rawMediaKey);
            if (normMedia.Length == 0) return "";
            string normModel = string.IsNullOrWhiteSpace(modelId) ? SenseVoiceSmallModelId : modelId.Trim().ToLowerInvariant();
            string normLang = string.IsNullOrWhiteSpace(languageHint) ? "auto" : languageHint.Trim().ToLowerInvariant();
            string seed = normMedia + "|" + normModel + "|" + normLang;
            string hex = ComputeSha256Hex(Encoding.UTF8.GetBytes(seed));
            return "asr_" + hex.Substring(0, 24);
        }

        public static List<OfflineAsrTimeRange> MergeCoveredRanges(
            IReadOnlyList<OfflineAsrTimeRange> ranges,
            long gapToleranceMs = DefaultCoverageGapToleranceMs)
        {
            var result = new List<OfflineAsrTimeRange>();
            if (ranges == null || ranges.Count == 0) return result;

            var sorted = new List<OfflineAsrTimeRange>(ranges.Count);
            for (int i = 0; i < ranges.Count; i++)
            {
                if (ranges[i].EndMs > ranges[i].StartMs)
                    sorted.Add(ranges[i]);
            }
            if (sorted.Count == 0) return result;

            sorted.Sort((a, b) =>
            {
                int cmp = a.StartMs.CompareTo(b.StartMs);
                return cmp != 0 ? cmp : a.EndMs.CompareTo(b.EndMs);
            });

            long tol = gapToleranceMs < 0L ? 0L : gapToleranceMs;
            long curStart = sorted[0].StartMs;
            long curEnd = sorted[0].EndMs;
            for (int i = 1; i < sorted.Count; i++)
            {
                if (sorted[i].StartMs <= curEnd + tol)
                {
                    if (sorted[i].EndMs > curEnd) curEnd = sorted[i].EndMs;
                }
                else
                {
                    result.Add(new OfflineAsrTimeRange(curStart, curEnd));
                    curStart = sorted[i].StartMs;
                    curEnd = sorted[i].EndMs;
                }
            }
            result.Add(new OfflineAsrTimeRange(curStart, curEnd));
            return result;
        }

        public static bool IsRangeCovered(IReadOnlyList<OfflineAsrTimeRange> mergedRanges, long startMs, long endMs)
        {
            if (mergedRanges == null || mergedRanges.Count == 0 || endMs <= startMs) return false;
            long s = startMs < 0L ? 0L : startMs;
            for (int i = 0; i < mergedRanges.Count; i++)
            {
                if (mergedRanges[i].StartMs <= s && mergedRanges[i].EndMs >= endMs)
                    return true;
            }
            return false;
        }

        public static List<string> SelectCacheEvictions(
            IReadOnlyList<OfflineAsrCacheEntryMeta> entries,
            long maxTotalBytes = MaxSubtitleCacheBytes,
            int maxEntryCount = MaxSubtitleCacheEntries,
            string protectedCacheKey = "")
        {
            var toEvict = new List<string>();
            if (entries == null || entries.Count == 0) return toEvict;

            long totalBytes = 0L;
            var sortable = new List<OfflineAsrCacheEntryMeta>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                totalBytes += entries[i].SizeBytes;
                sortable.Add(entries[i]);
            }

            long byteCap = maxTotalBytes < 1024L ? 1024L : maxTotalBytes;
            int countCap = maxEntryCount < 1 ? 1 : maxEntryCount;
            if (totalBytes <= byteCap && sortable.Count <= countCap) return toEvict;

            sortable.Sort((a, b) =>
            {
                int cmp = a.LastModifiedUnixMs.CompareTo(b.LastModifiedUnixMs);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.CacheKey, b.CacheKey);
            });

            int remainingCount = sortable.Count;
            for (int i = 0; i < sortable.Count && (totalBytes > byteCap || remainingCount > countCap); i++)
            {
                var item = sortable[i];
                if (!string.IsNullOrEmpty(protectedCacheKey) &&
                    string.Equals(item.CacheKey, protectedCacheKey, StringComparison.Ordinal))
                    continue;
                toEvict.Add(item.CacheKey);
                totalBytes -= item.SizeBytes;
                remainingCount--;
            }
            return toEvict;
        }

        public static string SerializeCacheJson(OfflineAsrCacheDocument doc)
        {
            var safe = doc ?? new OfflineAsrCacheDocument();
            var sb = new StringBuilder(512);
            sb.Append("{\"version\":");
            sb.Append(CacheSchemaVersion);
            sb.Append(",\"cacheKey\":");
            AppendJsonString(sb, safe.CacheKey ?? "");
            sb.Append(",\"normalizedMediaKey\":");
            AppendJsonString(sb, safe.NormalizedMediaKey ?? "");
            sb.Append(",\"modelId\":");
            AppendJsonString(sb, safe.ModelId ?? "");
            sb.Append(",\"sourceLanguage\":");
            AppendJsonString(sb, safe.SourceLanguage ?? "");
            sb.Append(",\"translationLanguage\":");
            AppendJsonString(sb, safe.TranslationLanguage ?? "");
            sb.Append(",\"durationMs\":");
            sb.Append(Math.Max(0L, safe.DurationMs).ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"complete\":");
            sb.Append(safe.Complete ? "true" : "false");
            sb.Append(",\"updatedAtUnixMs\":");
            sb.Append(safe.UpdatedAtUnixMs.ToString(CultureInfo.InvariantCulture));

            sb.Append(",\"coveredRanges\":[");
            var mergedRanges = MergeCoveredRanges(safe.CoveredRanges);
            for (int i = 0; i < mergedRanges.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[');
                sb.Append(mergedRanges[i].StartMs.ToString(CultureInfo.InvariantCulture));
                sb.Append(',');
                sb.Append(mergedRanges[i].EndMs.ToString(CultureInfo.InvariantCulture));
                sb.Append(']');
            }
            sb.Append("],\"cues\":[");
            if (safe.Cues != null)
            {
                bool first = true;
                for (int i = 0; i < safe.Cues.Count; i++)
                {
                    var cue = safe.Cues[i];
                    if (cue == null || cue.EndMs <= cue.StartMs || string.IsNullOrWhiteSpace(cue.Text)) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"id\":");
                    AppendJsonString(sb, cue.Id ?? "");
                    sb.Append(",\"startMs\":");
                    sb.Append(Math.Max(0L, cue.StartMs).ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"endMs\":");
                    sb.Append(cue.EndMs.ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"text\":");
                    AppendJsonString(sb, cue.Text);
                    if (!string.IsNullOrEmpty(cue.Translation))
                    {
                        sb.Append(",\"translation\":");
                        AppendJsonString(sb, cue.Translation);
                    }
                    sb.Append('}');
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static bool TryDeserializeCacheJson(string json, out OfflineAsrCacheDocument doc)
        {
            doc = null;
            if (string.IsNullOrWhiteSpace(json)) return false;
            if (!JsonLite.TryParse(json, out object parsed) || !(parsed is Dictionary<string, object> root))
                return false;

            if (!JsonLite.TryGetLong(root, "version", out long ver) || ver != CacheSchemaVersion)
                return false;

            var result = new OfflineAsrCacheDocument
            {
                Version = (int)ver,
                CacheKey = JsonLite.GetString(root, "cacheKey"),
                NormalizedMediaKey = JsonLite.GetString(root, "normalizedMediaKey"),
                ModelId = JsonLite.GetString(root, "modelId"),
                SourceLanguage = JsonLite.GetString(root, "sourceLanguage"),
                TranslationLanguage = JsonLite.GetString(root, "translationLanguage"),
                DurationMs = JsonLite.TryGetLong(root, "durationMs", out long dur) ? Math.Max(0L, dur) : 0L,
                Complete = JsonLite.GetBool(root, "complete"),
                UpdatedAtUnixMs = JsonLite.TryGetLong(root, "updatedAtUnixMs", out long upd) ? upd : 0L
            };

            if (root.TryGetValue("coveredRanges", out object rangesObj) && rangesObj is List<object> rangesList)
            {
                for (int i = 0; i < rangesList.Count; i++)
                {
                    if (rangesList[i] is List<object> pair && pair.Count >= 2 &&
                        JsonLite.TryAsLong(pair[0], out long rs) &&
                        JsonLite.TryAsLong(pair[1], out long re) &&
                        re > rs)
                    {
                        result.CoveredRanges.Add(new OfflineAsrTimeRange(rs, re));
                    }
                }
                result.CoveredRanges = MergeCoveredRanges(result.CoveredRanges);
            }

            if (root.TryGetValue("cues", out object cuesObj) && cuesObj is List<object> cuesList)
            {
                for (int i = 0; i < cuesList.Count; i++)
                {
                    if (!(cuesList[i] is Dictionary<string, object> row)) continue;
                    if (!JsonLite.TryGetLong(row, "startMs", out long startMs) ||
                        !JsonLite.TryGetLong(row, "endMs", out long endMs) ||
                        endMs <= startMs || startMs < 0L)
                        continue;
                    string text = JsonLite.GetString(row, "text").Trim();
                    if (text.Length == 0) continue;
                    result.Cues.Add(new ParsedSubtitleCue
                    {
                        Ordinal = result.Cues.Count + 1,
                        Id = JsonLite.GetString(row, "id"),
                        StartMs = startMs,
                        EndMs = endMs,
                        Text = text,
                        Translation = JsonLite.GetString(row, "translation").Trim()
                    });
                }
                result.Cues = MergeIncrementalCues(null, result.Cues);
            }

            doc = result;
            return true;
        }

        /// <summary>
        /// Validates deserialized cache document identity and sanitizes its <see cref="OfflineAsrCacheDocument.Complete"/>
        /// flag against actual contiguous covered ranges (P1-05).
        /// </summary>
        public static bool ValidateCacheDocument(
            OfflineAsrCacheDocument doc,
            string expectedCacheKey,
            string expectedNormalizedMediaKey,
            string expectedModelId)
        {
            if (doc == null || doc.Version != CacheSchemaVersion) return false;
            if (!string.IsNullOrEmpty(expectedCacheKey) &&
                !string.Equals(doc.CacheKey, expectedCacheKey, StringComparison.Ordinal))
                return false;
            if (!string.IsNullOrEmpty(expectedNormalizedMediaKey) &&
                (string.IsNullOrEmpty(doc.NormalizedMediaKey) ||
                 !string.Equals(doc.NormalizedMediaKey, expectedNormalizedMediaKey, StringComparison.Ordinal)))
                return false;
            if (!string.IsNullOrEmpty(expectedModelId) &&
                !string.Equals(doc.ModelId, expectedModelId, StringComparison.OrdinalIgnoreCase))
                return false;

            doc.CoveredRanges = MergeCoveredRanges(doc.CoveredRanges, DefaultCoverageGapToleranceMs);
            if (doc.Complete)
            {
                // Complete cache requires known positive duration AND provable contiguous coverage from 0 to duration (P1-05).
                bool coverageValid = doc.DurationMs > 0L
                    && doc.CoveredRanges.Count > 0
                    && IsRangeCovered(doc.CoveredRanges, 0L, Math.Max(1L, doc.DurationMs - DefaultCoverageGapToleranceMs));
                if (!coverageValid)
                    doc.Complete = false;
            }
            return true;
        }

        public static bool TryExtractHttpOrigin(string rawUrl, out string origin)
        {
            origin = "";
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.IsNullOrWhiteSpace(uri.Host)) return false;
            origin = uri.Scheme.ToLowerInvariant() + "://" + uri.Host.ToLowerInvariant() + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        public static bool IsApiKeyAllowedForEndpoint(string endpointUrl, out string error)
        {
            error = "";
            if (!ValidateCustomEndpointUrl(endpointUrl, out string normalized, out error))
                return false;
            var uri = new Uri(normalized);
            if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return true;
            if (IsLoopbackOrPrivateLanHost(uri.Host))
                return true;
            error = "携带 API Key 时公网接口必须使用 https://（仅本地/局域网允许 http://）";
            return false;
        }

        public static bool TryParseContentRangeStart(string contentRangeHeader, out long rangeStart)
        {
            rangeStart = -1L;
            if (string.IsNullOrWhiteSpace(contentRangeHeader)) return false;
            string s = contentRangeHeader.Trim();
            if (!s.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase)) return false;
            int dash = s.IndexOf('-', 6);
            if (dash <= 6) return false;
            string startStr = s.Substring(6, dash - 6).Trim();
            return long.TryParse(startStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out rangeStart) && rangeStart >= 0L;
        }

        // ==================== Real-Time Translation Rules & Fallback ====================

        public static int ClampTranslationTimeoutMs(int timeoutMs)
        {
            if (timeoutMs < MinTranslationTimeoutMs) return MinTranslationTimeoutMs;
            if (timeoutMs > MaxTranslationTimeoutMs) return MaxTranslationTimeoutMs;
            return timeoutMs;
        }

        public static bool ValidateCustomEndpointUrl(string rawUrl, out string normalizedUrl, out string error)
        {
            normalizedUrl = "";
            error = "";
            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                error = "请填写自定义翻译接口地址";
                return false;
            }
            string trimmed = rawUrl.Trim();
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (trimmed[i] < 0x20 || trimmed[i] == 0x7F)
                {
                    error = "接口地址包含非法字符";
                    return false;
                }
            }
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri uri))
            {
                error = "接口地址格式无效";
                return false;
            }
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                error = "仅支持 http:// 或 https:// 翻译接口";
                return false;
            }
            if (string.IsNullOrWhiteSpace(uri.Host))
            {
                error = "接口地址缺少主机名";
                return false;
            }
            normalizedUrl = uri.AbsoluteUri;
            return true;
        }

        public static string NormalizeAsrLanguageCode(string rawLang)
        {
            if (string.IsNullOrWhiteSpace(rawLang)) return "";

            // SenseVoice / sherpa-onnx emits angle-bracketed tokens like "<|en|>", "<|zh|>",
            // "<|nospeech|>", or chained tags "<|en|><|NEUTRAL|><|Speech|>". Extract the first valid language token.
            string trimmed = rawLang.Trim();
            if (trimmed.IndexOf("<|", StringComparison.Ordinal) >= 0)
            {
                int i = 0;
                while (i < trimmed.Length)
                {
                    int open = trimmed.IndexOf("<|", i, StringComparison.Ordinal);
                    if (open < 0) break;
                    int close = trimmed.IndexOf("|>", open + 2, StringComparison.Ordinal);
                    if (close <= open + 2) break;
                    string tok = trimmed.Substring(open + 2, close - (open + 2));
                    string canonical = CanonicalizeIsoLangToken(tok);
                    if (canonical.Length > 0) return canonical;
                    i = close + 2;
                }
                return "";
            }

            return CanonicalizeIsoLangToken(trimmed);
        }

        static string CanonicalizeIsoLangToken(string rawToken)
        {
            if (string.IsNullOrWhiteSpace(rawToken)) return "";
            string l = rawToken.Trim().Replace('_', '-').ToLowerInvariant();
            if (l.Length == 0 || l == "auto" || l == "unknown" || l == "und" || l == "multi"
                || l == "nospeech" || l == "speech" || l == "neutral" || l == "bgm"
                || l.StartsWith("emo_", StringComparison.Ordinal)
                || l.StartsWith("event_", StringComparison.Ordinal)
                || l.StartsWith("lang_", StringComparison.Ordinal))
                return "";

            if (l == "zh" || l == "zh-cn" || l == "zh-hans" || l == "zh-sg") return "zh-CN";
            if (l == "zh-tw" || l == "zh-hant" || l == "zh-hk" || l == "zh-mo" || l == "yue") return "zh-TW";
            if (l == "en" || l.StartsWith("en-", StringComparison.Ordinal)) return "en";
            if (l == "ja" || l == "jp" || l.StartsWith("ja-", StringComparison.Ordinal)) return "ja";
            if (l == "ko" || l == "kr" || l.StartsWith("ko-", StringComparison.Ordinal)) return "ko";

            int dash = l.IndexOf('-');
            string primary = dash > 0 ? l.Substring(0, dash) : l;
            if (primary.Length != 2) return "";
            char c0 = primary[0];
            char c1 = primary[1];
            if (c0 < 'a' || c0 > 'z' || c1 < 'a' || c1 > 'z') return "";
            if (dash > 0)
            {
                string sub = l.Substring(dash + 1);
                if (sub.Length < 2 || sub.Length > 4) return "";
                for (int k = 0; k < sub.Length; k++)
                {
                    char ch = sub[k];
                    if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))) return "";
                }
            }

            switch (primary)
            {
                case "ar": case "bg": case "bn": case "ca": case "cs": case "da": case "de":
                case "el": case "es": case "fa": case "fi": case "fr": case "he": case "hi":
                case "hr": case "hu": case "id": case "it": case "ms": case "nl": case "no":
                case "pl": case "pt": case "ro": case "ru": case "sk": case "sr": case "sv":
                case "ta": case "te": case "th": case "tl": case "tr": case "uk": case "ur":
                case "vi":
                    return primary;
                default:
                    return "";
            }
        }

        public static string BuildTranslationMemoKey(string sourceText, string sourceLang, string targetLang)
        {
            string s = (sourceText ?? "").Trim();
            string normSrc = NormalizeAsrLanguageCode(sourceLang);
            string sl = normSrc.Length == 0 ? "auto" : normSrc.ToLowerInvariant();
            string tl = string.IsNullOrWhiteSpace(targetLang) ? "zh-hans" : targetLang.Trim().ToLowerInvariant();
            return sl + "|" + tl + "|" + s;
        }

        public static string InferFreeTranslateSourceLang(string sourceText, string sourceLang, string targetLang)
        {
            string mapped = NormalizeAsrLanguageCode(sourceLang);
            if (mapped.Length > 0)
                return mapped;

            string text = (sourceText ?? "").Trim();
            int cjk = 0, latin = 0, kana = 0, hangul = 0, cyrillic = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if ((ch >= '\u3040' && ch <= '\u309F') || (ch >= '\u30A0' && ch <= '\u30FF')) kana++;
                else if ((ch >= '\uAC00' && ch <= '\uD7AF') || (ch >= '\u1100' && ch <= '\u11FF')) hangul++;
                else if (ch >= '\u4E00' && ch <= '\u9FFF') cjk++;
                else if (ch >= '\u0400' && ch <= '\u04FF') cyrillic++;
                else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z')) latin++;
            }
            if (kana > 0) return "ja";
            if (hangul > 0) return "ko";
            if (cyrillic > latin && cyrillic > 0) return "ru";
            if (cjk > 0 && cjk >= latin) return "zh-CN";
            if (latin > 0) return "en";
            string target = MapToGoogleLangCode(string.IsNullOrWhiteSpace(targetLang) ? "zh-Hans" : targetLang);
            return target.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en";
        }

        public static string BuildMyMemoryTranslateUrl(string sourceText, string sourceLang, string targetLang)
        {
            string text = (sourceText ?? "").Trim();
            if (text.Length == 0) return "";
            // MyMemory GET endpoint enforces a 500-character query limit.
            if (text.Length > 450)
            {
                int cut = text.LastIndexOf(' ', 450);
                text = (cut > 300 ? text.Substring(0, cut) : text.Substring(0, 450)).Trim();
            }
            string sl = InferFreeTranslateSourceLang(text, sourceLang, targetLang);
            string tl = MapToGoogleLangCode(string.IsNullOrWhiteSpace(targetLang) ? "zh-Hans" : targetLang);
            if (string.Equals(tl, "auto", StringComparison.OrdinalIgnoreCase)) tl = "zh-CN";
            if (string.Equals(sl, tl, StringComparison.OrdinalIgnoreCase)) return "";
            return "https://api.mymemory.translated.net/get?q="
                + Uri.EscapeDataString(text)
                + "&langpair=" + Uri.EscapeDataString(sl + "|" + tl);
        }

        public static bool TryParseMyMemoryTranslateResponse(string json, out string translated)
        {
            translated = "";
            if (string.IsNullOrWhiteSpace(json)) return false;
            if (!JsonLite.TryParse(json, out object parsed) || !(parsed is Dictionary<string, object> root))
                return false;
            if (root.TryGetValue("quotaFinished", out object quotaObj) && quotaObj is bool qf && qf)
                return false;
            if (root.TryGetValue("responseStatus", out object statusObj) && statusObj != null)
            {
                int statusCode = 0;
                if (statusObj is double sd) statusCode = (int)Math.Round(sd);
                else if (statusObj is long sl) statusCode = (int)sl;
                else if (statusObj is int si) statusCode = si;
                else int.TryParse(statusObj.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out statusCode);
                if (statusCode != 200) return false;
            }
            if (!root.TryGetValue("responseData", out object dataObj) || !(dataObj is Dictionary<string, object> data))
                return false;
            if (!data.TryGetValue("translatedText", out object textObj) || !(textObj is string raw))
                return false;
            string clean = raw.Trim();
            if (clean.Length == 0
                || clean.StartsWith("MYMEMORY WARNING:", StringComparison.OrdinalIgnoreCase)
                || clean.StartsWith("PLEASE SELECT TWO DISTINCT LANGUAGES", StringComparison.OrdinalIgnoreCase)
                || clean.StartsWith("INVALID ", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            translated = clean;
            return true;
        }

        public static string BuildFreeWebTranslateUrl(string sourceText, string sourceLang, string targetLang)
        {
            string sl = string.IsNullOrWhiteSpace(sourceLang) ? "auto" : MapToGoogleLangCode(sourceLang);
            string tl = MapToGoogleLangCode(string.IsNullOrWhiteSpace(targetLang) ? "zh-Hans" : targetLang);
            string q = Uri.EscapeDataString((sourceText ?? "").Trim());
            return "https://translate.googleapis.com/translate_a/single?client=gtx&sl="
                + Uri.EscapeDataString(sl)
                + "&tl=" + Uri.EscapeDataString(tl)
                + "&dt=t&q=" + q;
        }

        public static bool TryParseFreeWebTranslateResponse(string json, out string translated)
        {
            translated = "";
            if (string.IsNullOrWhiteSpace(json)) return false;
            if (TryParseMyMemoryTranslateResponse(json, out translated))
                return true;
            if (!JsonLite.TryParse(json, out object parsed) || !(parsed is List<object> root) || root.Count == 0)
                return false;
            if (!(root[0] is List<object> segments)) return false;

            var sb = new StringBuilder();
            for (int i = 0; i < segments.Count; i++)
            {
                if (segments[i] is List<object> seg && seg.Count > 0 && seg[0] is string piece && piece.Length > 0)
                    sb.Append(piece);
            }
            translated = sb.ToString().Trim();
            return translated.Length > 0;
        }

        public static string BuildCustomTranslateRequestBody(
            string endpointUrl,
            string sourceText,
            string sourceLang,
            string targetLang,
            string customModel)
        {
            string safeText = (sourceText ?? "").Trim();
            string safeTarget = string.IsNullOrWhiteSpace(targetLang) ? "zh-Hans" : targetLang.Trim();
            string normSrc = NormalizeAsrLanguageCode(sourceLang);
            string safeSource = normSrc.Length == 0 ? "auto" : MapToLibreLangCode(normSrc);
            string urlLower = (endpointUrl ?? "").Trim().ToLowerInvariant();

            var sb = new StringBuilder(256);
            if (urlLower.IndexOf("/chat/completions", StringComparison.Ordinal) >= 0)
            {
                string model = string.IsNullOrWhiteSpace(customModel) ? "gpt-4o-mini" : customModel.Trim();
                sb.Append("{\"model\":");
                AppendJsonString(sb, model);
                sb.Append(",\"temperature\":0,\"messages\":[{\"role\":\"system\",\"content\":");
                AppendJsonString(sb, "Translate the following subtitle line into " + safeTarget + ". Output only the translation with no quotes or explanations.");
                sb.Append("},{\"role\":\"user\",\"content\":");
                AppendJsonString(sb, safeText);
                sb.Append("}]}");
                return sb.ToString();
            }

            // LibreTranslate / simple JSON translation API contract.
            sb.Append("{\"q\":");
            AppendJsonString(sb, safeText);
            sb.Append(",\"source\":");
            AppendJsonString(sb, safeSource);
            sb.Append(",\"target\":");
            AppendJsonString(sb, MapToLibreLangCode(safeTarget));
            sb.Append(",\"format\":\"text\"}");
            return sb.ToString();
        }

        public static bool TryParseCustomTranslateResponse(string json, out string translated)
        {
            translated = "";
            if (string.IsNullOrWhiteSpace(json)) return false;
            if (!JsonLite.TryParse(json, out object parsed)) return false;

            if (parsed is Dictionary<string, object> obj)
            {
                // OpenAI-compatible chat completions: choices[0].message.content
                if (obj.TryGetValue("choices", out object choicesObj) && choicesObj is List<object> choices && choices.Count > 0)
                {
                    if (choices[0] is Dictionary<string, object> c0 &&
                        c0.TryGetValue("message", out object msgObj) && msgObj is Dictionary<string, object> msg)
                    {
                        string content = JsonLite.GetString(msg, "content").Trim();
                        if (content.Length > 0)
                        {
                            translated = content;
                            return true;
                        }
                    }
                }
                // LibreTranslate: translatedText
                string libre = JsonLite.GetString(obj, "translatedText").Trim();
                if (libre.Length > 0) { translated = libre; return true; }

                // DeepL: translations[0].text
                if (obj.TryGetValue("translations", out object trObj) && trObj is List<object> trList && trList.Count > 0)
                {
                    if (trList[0] is Dictionary<string, object> t0)
                    {
                        string t = JsonLite.GetString(t0, "text").Trim();
                        if (t.Length > 0) { translated = t; return true; }
                    }
                }

                // Simple generic key
                string generic = JsonLite.GetString(obj, "translation").Trim();
                if (generic.Length > 0) { translated = generic; return true; }
                generic = JsonLite.GetString(obj, "text").Trim();
                if (generic.Length > 0) { translated = generic; return true; }
            }
            return false;
        }

        /// <summary>
        /// Guarantees translation failures/timeouts never drop, delay, or hide original ASR text.
        /// </summary>
        public static ParsedSubtitleCue ApplyTranslationOrFallback(
            ParsedSubtitleCue originalCue,
            string translatedText,
            bool translationSucceeded)
        {
            if (originalCue == null) return null;
            var copy = CloneCue(originalCue);
            if (!translationSucceeded || string.IsNullOrWhiteSpace(translatedText))
            {
                copy.Translation = "";
                return copy;
            }
            string cleanTrans = CollapseWhitespace(translatedText);
            if (string.Equals(cleanTrans, copy.Text, StringComparison.OrdinalIgnoreCase))
            {
                copy.Translation = "";
                return copy;
            }
            copy.Translation = cleanTrans;
            return copy;
        }

        // ==================== Internal Helpers ====================

        static string MapToGoogleLangCode(string lang)
        {
            string normalized = NormalizeAsrLanguageCode(lang);
            return normalized.Length == 0 ? "auto" : normalized;
        }

        static string MapToLibreLangCode(string lang)
        {
            string normalized = NormalizeAsrLanguageCode(lang);
            if (normalized.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return "zh";
            return normalized.Length == 0 ? "zh" : normalized;
        }

        static ParsedSubtitleCue CloneCue(ParsedSubtitleCue c)
        {
            return new ParsedSubtitleCue
            {
                Ordinal = c.Ordinal,
                Id = c.Id ?? "",
                StartMs = c.StartMs,
                EndMs = c.EndMs,
                Text = (c.Text ?? "").Trim(),
                Translation = (c.Translation ?? "").Trim()
            };
        }

        static bool IsHttpOrHttpsUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri)) return false;
            return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        static bool IsLoopbackOrPrivateLanHost(string host)
        {
            string h = (host ?? "").Trim();
            if (h.Length == 0) return false;
            if (h.Length >= 2 && h[0] == '[' && h[h.Length - 1] == ']')
                h = h.Substring(1, h.Length - 2);
            if (string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase))
                return true;

            // Strict IP parsing prevents hostname-prefix spoofing such as 10.example.invalid (P1-12).
            if (!IPAddress.TryParse(h, out IPAddress ip))
                return false;

            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b.Length != 4) return false;
                if (b[0] == 10) return true;                                // RFC1918 /8
                if (b[0] == 127) return true;                               // Loopback /8
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;   // RFC1918 /12
                if (b[0] == 192 && b[1] == 168) return true;                // RFC1918 /16
                if (b[0] == 169 && b[1] == 254) return true;                // Link-local /16
                return false;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal) return true;
                byte[] b = ip.GetAddressBytes();
                if (b.Length == 16 && (b[0] & 0xFE) == 0xFC) return true;   // fc00::/7 unique local
                return false;
            }

            return false;
        }

        static string ExtractCanonicalIdentityQuery(string rawQuery)
        {
            if (string.IsNullOrWhiteSpace(rawQuery)) return "";
            string q = rawQuery[0] == '?' ? rawQuery.Substring(1) : rawQuery;
            if (q.Length == 0) return "";
            string[] pairs = q.Split('&');
            var kept = new List<string>(pairs.Length);
            for (int i = 0; i < pairs.Length; i++)
            {
                string p = pairs[i];
                if (string.IsNullOrEmpty(p)) continue;
                int eq = p.IndexOf('=');
                string rawKey = eq >= 0 ? p.Substring(0, eq) : p;
                string keyLower = rawKey.Trim().ToLowerInvariant();
                if (keyLower.Length == 0 || IsEphemeralOrSecretQueryParam(keyLower)) continue;
                string rawVal = eq >= 0 ? p.Substring(eq + 1) : "";
                kept.Add(keyLower + "=" + rawVal);
            }
            if (kept.Count == 0) return "";
            kept.Sort(StringComparer.Ordinal);
            return string.Join("&", kept);
        }

        static bool IsEphemeralOrSecretQueryParam(string keyLower)
        {
            return keyLower == "token" || keyLower == "auth" || keyLower == "key"
                || keyLower == "api_key" || keyLower == "apikey" || keyLower == "access_token"
                || keyLower == "refresh_token" || keyLower == "sig" || keyLower == "signature"
                || keyLower == "sign" || keyLower == "hmac" || keyLower == "policy"
                || keyLower == "expires" || keyLower == "expire" || keyLower == "exp"
                || keyLower == "deadline" || keyLower == "timestamp" || keyLower == "ts"
                || keyLower == "nonce" || keyLower == "session" || keyLower == "sid"
                || keyLower == "cookie" || keyLower == "awsaccesskeyid" || keyLower == "ossaccesskeyid"
                || keyLower == "security-token" || keyLower == "x-amz-signature"
                || keyLower == "fbclid" || keyLower == "gclid"
                || keyLower.StartsWith("x-amz-", StringComparison.Ordinal)
                || keyLower.StartsWith("x-oss-", StringComparison.Ordinal)
                || keyLower.StartsWith("x-cos-", StringComparison.Ordinal)
                || keyLower.StartsWith("x-goog-", StringComparison.Ordinal)
                || keyLower.StartsWith("utm_", StringComparison.Ordinal);
        }

        static string BytesToLowerHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            const string hex = "0123456789abcdef";
            var chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                int b = bytes[i];
                chars[i * 2] = hex[(b >> 4) & 0xF];
                chars[i * 2 + 1] = hex[b & 0xF];
            }
            return new string(chars);
        }

        static string CollapseWhitespace(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var sb = new StringBuilder(s.Length);
            bool prevSpace = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0 && !prevSpace)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
            }
            int len = sb.Length;
            while (len > 0 && sb[len - 1] == ' ') len--;
            return len == sb.Length ? sb.ToString() : sb.ToString(0, len);
        }

        static bool IsOnlyPunctuation(string s)
        {
            if (string.IsNullOrEmpty(s)) return true;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsLetterOrDigit(c)) return false;
            }
            return true;
        }

        static double MeasureDisplayUnits(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0.0;
            double units = 0.0;
            for (int i = 0; i < text.Length; i++)
                units += IsWideChar(text[i]) ? 1.0 : 0.5;
            return units;
        }

        static bool IsWideChar(char c)
        {
            return (c >= 0x2E80 && c <= 0x9FFF)
                || (c >= 0xAC00 && c <= 0xD7AF)
                || (c >= 0xF900 && c <= 0xFAFF)
                || (c >= 0xFF00 && c <= 0xFFEF);
        }

        static bool IsStrongBreakChar(char c)
        {
            return c == '。' || c == '！' || c == '？' || c == '.' || c == '!' || c == '?' || c == '；' || c == ';';
        }

        static bool IsSoftBreakChar(char c)
        {
            return c == '，' || c == ',' || c == '、' || c == '：' || c == ':' || char.IsWhiteSpace(c);
        }

        static List<string> SplitTextAtNaturalBoundaries(string text, double targetUnits, int hardMaxUnits)
        {
            var parts = new List<string>();
            int pos = 0;
            int n = text.Length;
            while (pos < n)
            {
                while (pos < n && char.IsWhiteSpace(text[pos])) pos++;
                if (pos >= n) break;

                double remainUnits = MeasureDisplayUnits(text.Substring(pos));
                if (remainUnits <= hardMaxUnits && remainUnits <= targetUnits * 1.25)
                {
                    string tail = text.Substring(pos).Trim();
                    if (tail.Length > 0) parts.Add(tail);
                    break;
                }

                double acc = 0.0;
                int bestStrong = -1;
                int bestSoft = -1;
                int hardIdx = n;
                double minSplitUnits = Math.Max(4.0, targetUnits * 0.55);

                for (int i = pos; i < n; i++)
                {
                    char c = text[i];
                    acc += IsWideChar(c) ? 1.0 : 0.5;
                    if (acc >= minSplitUnits)
                    {
                        if (IsStrongBreakChar(c)) bestStrong = i + 1;
                        else if (IsSoftBreakChar(c)) bestSoft = i + 1;
                    }
                    if (acc >= targetUnits && bestStrong > pos)
                    {
                        hardIdx = bestStrong;
                        break;
                    }
                    if (acc >= hardMaxUnits)
                    {
                        hardIdx = i + 1;
                        break;
                    }
                }

                int splitAt = bestStrong > pos ? bestStrong : (bestSoft > pos ? bestSoft : hardIdx);
                if (splitAt <= pos) splitAt = Math.Min(n, pos + 1);

                string segment = text.Substring(pos, splitAt - pos).Trim();
                if (segment.Length > 0) parts.Add(segment);
                pos = splitAt;
            }
            return parts;
        }

        static void AppendJsonString(StringBuilder sb, string value)
        {
            sb.Append('"');
            if (!string.IsNullOrEmpty(value))
            {
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20)
                                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            else
                                sb.Append(c);
                            break;
                    }
                }
            }
            sb.Append('"');
        }

        // Minimal RFC-8259 JSON parser (.NET Standard 2.1 dependency-free).
        static class JsonLite
        {
            const int MaxDepth = 64;

            public static bool TryParse(string json, out object value)
            {
                value = null;
                if (string.IsNullOrWhiteSpace(json)) return false;
                int idx = 0;
                if (!ParseValue(json, ref idx, 0, out value)) return false;
                SkipWs(json, ref idx);
                return idx == json.Length;
            }

            public static string GetString(Dictionary<string, object> dict, string key)
            {
                if (dict != null && dict.TryGetValue(key, out object obj) && obj is string s)
                    return s;
                return "";
            }

            public static bool GetBool(Dictionary<string, object> dict, string key)
            {
                return dict != null && dict.TryGetValue(key, out object obj) && obj is bool b && b;
            }

            public static bool TryGetLong(Dictionary<string, object> dict, string key, out long value)
            {
                value = 0L;
                return dict != null && dict.TryGetValue(key, out object obj) && TryAsLong(obj, out value);
            }

            public static bool TryAsLong(object obj, out long value)
            {
                value = 0L;
                if (obj is long l) { value = l; return true; }
                if (obj is double d && !double.IsNaN(d) && !double.IsInfinity(d) && d >= long.MinValue && d <= long.MaxValue)
                {
                    value = (long)Math.Round(d);
                    return true;
                }
                return false;
            }

            static bool ParseValue(string s, ref int idx, int depth, out object value)
            {
                value = null;
                if (depth > MaxDepth) return false;
                SkipWs(s, ref idx);
                if (idx >= s.Length) return false;
                char c = s[idx];
                if (c == '{') return ParseObject(s, ref idx, depth + 1, out value);
                if (c == '[') return ParseArray(s, ref idx, depth + 1, out value);
                if (c == '"')
                {
                    if (!ParseString(s, ref idx, out string str)) return false;
                    value = str;
                    return true;
                }
                if (c == 't' && MatchLiteral(s, ref idx, "true")) { value = true; return true; }
                if (c == 'f' && MatchLiteral(s, ref idx, "false")) { value = false; return true; }
                if (c == 'n' && MatchLiteral(s, ref idx, "null")) { value = null; return true; }
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(s, ref idx, out value);
                return false;
            }

            static bool ParseObject(string s, ref int idx, int depth, out object value)
            {
                value = null;
                idx++; // '{'
                var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWs(s, ref idx);
                if (idx < s.Length && s[idx] == '}') { idx++; value = dict; return true; }

                while (idx < s.Length)
                {
                    SkipWs(s, ref idx);
                    if (idx >= s.Length || s[idx] != '"') return false;
                    if (!ParseString(s, ref idx, out string key)) return false;
                    SkipWs(s, ref idx);
                    if (idx >= s.Length || s[idx] != ':') return false;
                    idx++;
                    if (!ParseValue(s, ref idx, depth, out object val)) return false;
                    dict[key] = val;
                    SkipWs(s, ref idx);
                    if (idx >= s.Length) return false;
                    if (s[idx] == '}') { idx++; value = dict; return true; }
                    if (s[idx] != ',') return false;
                    idx++;
                }
                return false;
            }

            static bool ParseArray(string s, ref int idx, int depth, out object value)
            {
                value = null;
                idx++; // '['
                var list = new List<object>();
                SkipWs(s, ref idx);
                if (idx < s.Length && s[idx] == ']') { idx++; value = list; return true; }

                while (idx < s.Length)
                {
                    if (!ParseValue(s, ref idx, depth, out object elem)) return false;
                    list.Add(elem);
                    SkipWs(s, ref idx);
                    if (idx >= s.Length) return false;
                    if (s[idx] == ']') { idx++; value = list; return true; }
                    if (s[idx] != ',') return false;
                    idx++;
                }
                return false;
            }

            static bool ParseString(string s, ref int idx, out string result)
            {
                result = "";
                idx++; // '"'
                var sb = new StringBuilder();
                while (idx < s.Length)
                {
                    char c = s[idx++];
                    if (c == '"') { result = sb.ToString(); return true; }
                    if (c < 0x20) return false;
                    if (c != '\\') { sb.Append(c); continue; }
                    if (idx >= s.Length) return false;
                    char esc = s[idx++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (idx + 4 > s.Length) return false;
                            if (!int.TryParse(s.Substring(idx, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                return false;
                            sb.Append((char)code);
                            idx += 4;
                            break;
                        default:
                            return false;
                    }
                }
                return false;
            }

            static bool ParseNumber(string s, ref int idx, out object value)
            {
                value = null;
                int start = idx;
                if (s[idx] == '-') idx++;
                if (idx >= s.Length || s[idx] < '0' || s[idx] > '9') return false;
                while (idx < s.Length && s[idx] >= '0' && s[idx] <= '9') idx++;
                bool isFloat = false;
                if (idx < s.Length && s[idx] == '.')
                {
                    isFloat = true;
                    idx++;
                    if (idx >= s.Length || s[idx] < '0' || s[idx] > '9') return false;
                    while (idx < s.Length && s[idx] >= '0' && s[idx] <= '9') idx++;
                }
                if (idx < s.Length && (s[idx] == 'e' || s[idx] == 'E'))
                {
                    isFloat = true;
                    idx++;
                    if (idx < s.Length && (s[idx] == '+' || s[idx] == '-')) idx++;
                    if (idx >= s.Length || s[idx] < '0' || s[idx] > '9') return false;
                    while (idx < s.Length && s[idx] >= '0' && s[idx] <= '9') idx++;
                }
                string token = s.Substring(start, idx - start);
                if (!isFloat && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv))
                {
                    value = lv;
                    return true;
                }
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                {
                    value = dv;
                    return true;
                }
                return false;
            }

            static bool MatchLiteral(string s, ref int idx, string lit)
            {
                if (idx + lit.Length > s.Length) return false;
                for (int i = 0; i < lit.Length; i++)
                {
                    if (s[idx + i] != lit[i]) return false;
                }
                idx += lit.Length;
                return true;
            }

            static void SkipWs(string s, ref int idx)
            {
                while (idx < s.Length)
                {
                    char c = s[idx];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') idx++;
                    else break;
                }
            }
        }
    }
}
