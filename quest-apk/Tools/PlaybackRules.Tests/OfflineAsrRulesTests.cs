using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ABPlayer;
using Xunit;

namespace PlaybackRules.Tests
{
    public class OfflineAsrRulesTests
    {
        // ==================== 1. Model Catalog, Path Safety & SHA-256 Verification ====================

        [Fact]
        public void BuiltInCatalog_ContainsValidSenseVoiceAndMoonshineManifestsWithPinnedSha256()
        {
            var models = OfflineAsrRules.GetBuiltInModels();
            Assert.True(models.Count >= 3);

            var sv = OfflineAsrRules.FindModel(OfflineAsrRules.SenseVoiceSmallModelId);
            Assert.NotNull(sv);
            Assert.Equal(OfflineAsrEngineKind.SenseVoice, sv.EngineKind);
            Assert.True(sv.TotalExpectedBytes > 100_000_000L);
            Assert.True(OfflineAsrRules.ValidateManifest(sv, out string svErr), svErr);

            var mt = OfflineAsrRules.FindModel(OfflineAsrRules.MoonshineTinyModelId);
            Assert.NotNull(mt);
            Assert.Equal(OfflineAsrEngineKind.Moonshine, mt.EngineKind);
            Assert.Equal(5, mt.Files.Count);
            Assert.True(OfflineAsrRules.ValidateManifest(mt, out string mtErr), mtErr);

            var mb = OfflineAsrRules.FindModel(OfflineAsrRules.MoonshineBaseModelId);
            Assert.NotNull(mb);
            Assert.Equal(OfflineAsrEngineKind.Moonshine, mb.EngineKind);
            Assert.True(OfflineAsrRules.ValidateManifest(mb, out string mbErr), mbErr);

            for (int i = 0; i < models.Count; i++)
            {
                Assert.InRange(models[i].RecommendedThreads, OfflineAsrRules.MinInferenceThreads, OfflineAsrRules.MaxInferenceThreads);
                for (int f = 0; f < models[i].Files.Count; f++)
                {
                    Assert.True(OfflineAsrRules.IsValidSha256Hex(models[i].Files[f].Sha256Hex));
                    Assert.True(OfflineAsrRules.IsSafeRelativePath(models[i].Files[f].RelativePath));
                }
            }
        }

        [Theory]
        [InlineData("", false)]
        [InlineData("../evil.onnx", false)]
        [InlineData("sub/../../escape", false)]
        [InlineData("/abs/path.onnx", false)]
        [InlineData("win\\path.onnx", false)]
        [InlineData("C:model.onnx", false)]
        [InlineData("a/./b.onnx", false)]
        [InlineData("model.int8.onnx", true)]
        [InlineData("sub/tokens.txt", true)]
        public void IsSafeRelativePath_RejectsTraversalAndAbsolutePaths(string rel, bool expected)
        {
            Assert.Equal(expected, OfflineAsrRules.IsSafeRelativePath(rel));
        }

        [Fact]
        public void VerifySha256Hex_ValidatesDigestAndRejectsCorruptOrMalformed()
        {
            byte[] payload = Encoding.UTF8.GetBytes("abplayer-offline-asr-model-bytes");
            string digest = OfflineAsrRules.ComputeSha256Hex(payload);
            Assert.Equal(64, digest.Length);
            Assert.True(OfflineAsrRules.VerifySha256Hex(digest, digest.ToUpperInvariant()));

            using var ms = new MemoryStream(payload);
            Assert.Equal(digest, OfflineAsrRules.ComputeSha256Hex(ms));

            string tampered = (digest[0] == 'a' ? "b" : "a") + digest.Substring(1);
            Assert.False(OfflineAsrRules.VerifySha256Hex(tampered, digest));
            Assert.False(OfflineAsrRules.VerifySha256Hex("", digest));
            Assert.False(OfflineAsrRules.VerifySha256Hex(digest, "not-a-sha256"));
        }

        [Theory]
        [InlineData(0, 1000, 200, false, OfflineAsrResumeAction.StartFresh)]
        [InlineData(400, 1000, 206, true, OfflineAsrResumeAction.AppendFromOffset)]
        [InlineData(400, 1000, 200, true, OfflineAsrResumeAction.RestartFromZero)]
        [InlineData(400, 1000, 416, true, OfflineAsrResumeAction.ResetCorruptPart)]
        [InlineData(1000, 1000, 206, true, OfflineAsrResumeAction.AlreadyCompleteVerify)]
        [InlineData(1200, 1000, 206, true, OfflineAsrResumeAction.ResetCorruptPart)]
        public void ComputeResumeAction_HandlesRange206_200_416_AndCorruptSize(
            long existing, long expected, int status, bool reqRange, OfflineAsrResumeAction action)
        {
            Assert.Equal(action, OfflineAsrRules.ComputeResumeAction(existing, expected, status, reqRange));
        }

        [Fact]
        public async Task ModelStore_SupportsRangeResume_Sha256Verification_FailureCleanup_AndDiskReclaim()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "abp-asr-store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            byte[] fileBytes = new byte[128 * 1024];
            for (int i = 0; i < fileBytes.Length; i++) fileBytes[i] = (byte)((i * 31 + 17) & 0xFF);
            string goodSha = OfflineAsrRules.ComputeSha256Hex(fileBytes);
            string badSha = (goodSha[0] == '0' ? "1" : "0") + goodSha.Substring(1);

            int port = AllocateFreeTcpPort();
            string prefix = "http://127.0.0.1:" + port + "/";
            int rangeRequestsSeen = 0;

            using var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();

            using var cts = new CancellationTokenSource();
            var serverTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = listener.GetContext(); }
                    catch { break; }
                    try
                    {
                        string path = ctx.Request.Url.AbsolutePath;
                        if (path == "/model.bin")
                        {
                            string rangeHdr = ctx.Request.Headers["Range"];
                            long start = 0;
                            if (!string.IsNullOrEmpty(rangeHdr) && rangeHdr.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref rangeRequestsSeen);
                                string spec = rangeHdr.Substring(6).Split('-')[0];
                                long.TryParse(spec, out start);
                                if (start < 0 || start >= fileBytes.Length)
                                {
                                    ctx.Response.StatusCode = 416;
                                    ctx.Response.Close();
                                    continue;
                                }
                                int len = fileBytes.Length - (int)start;
                                ctx.Response.StatusCode = 206;
                                ctx.Response.ContentLength64 = len;
                                ctx.Response.AddHeader("Content-Range", "bytes " + start + "-" + (fileBytes.Length - 1) + "/" + fileBytes.Length);
                                ctx.Response.OutputStream.Write(fileBytes, (int)start, len);
                                ctx.Response.Close();
                                continue;
                            }
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentLength64 = fileBytes.Length;
                            ctx.Response.OutputStream.Write(fileBytes, 0, fileBytes.Length);
                            ctx.Response.Close();
                        }
                        else
                        {
                            ctx.Response.StatusCode = 404;
                            ctx.Response.Close();
                        }
                    }
                    catch { }
                }
            });

            try
            {
                var goodManifest = new OfflineAsrModelManifest
                {
                    ModelId = "test-sv",
                    DisplayName = "Test SV",
                    EngineKind = OfflineAsrEngineKind.SenseVoice,
                    Files = new List<OfflineAsrModelFileSpec>
                    {
                        new OfflineAsrModelFileSpec("model.int8.onnx", prefix + "model.bin", "", fileBytes.Length, goodSha)
                    }
                };
                var badManifest = new OfflineAsrModelManifest
                {
                    ModelId = "test-bad-sha",
                    DisplayName = "Test Bad SHA",
                    EngineKind = OfflineAsrEngineKind.Moonshine,
                    Files = new List<OfflineAsrModelFileSpec>
                    {
                        new OfflineAsrModelFileSpec("model.int8.onnx", prefix + "model.bin", "", fileBytes.Length, badSha)
                    }
                };

                var store = new OfflineAsrModelStore(tempRoot, new[] { goodManifest, badManifest });

                // Pre-populate first 48 KB into .part to verify genuine HTTP 206 Range resume.
                string modelDir = store.GetModelDirectory("test-sv");
                Directory.CreateDirectory(modelDir);
                string partFile = Path.Combine(modelDir, "model.int8.onnx.part");
                using (var fs = new FileStream(partFile, FileMode.Create, FileAccess.Write))
                    fs.Write(fileBytes, 0, 48 * 1024);

                Assert.False(store.IsModelInstalled("test-sv"));
                Assert.True(store.StartDownload("test-sv"));
                await store.WaitForDownloadAsync("test-sv", 8000);

                Assert.True(rangeRequestsSeen >= 1, "Expected HTTP Range resume request");
                Assert.True(store.IsModelInstalled("test-sv"));
                Assert.True(store.VerifyInstalledModelIntegrity("test-sv", out _));
                var usage = store.GetDiskUsage();
                Assert.Equal(fileBytes.Length, usage.InstalledModelBytes);
                Assert.Equal(0L, usage.PartialDownloadBytes);
                Assert.Equal(1, usage.InstalledModelCount);

                // Bad SHA-256 must fail verification and never promote to installed.
                Assert.True(store.StartDownload("test-bad-sha"));
                await store.WaitForDownloadAsync("test-bad-sha", 8000);
                var badStatus = store.GetStatus("test-bad-sha");
                Assert.Equal(OfflineAsrModelInstallState.Error, badStatus.State);
                Assert.False(store.IsModelInstalled("test-bad-sha"));
                Assert.False(File.Exists(Path.Combine(store.GetModelDirectory("test-bad-sha"), "model.int8.onnx.part")));

                // One-click cleanup reclaims all bytes.
                long freed = store.ClearAllModels();
                Assert.Equal(fileBytes.Length, freed);
                Assert.False(store.IsModelInstalled("test-sv"));
                Assert.Equal(0L, store.GetDiskUsage().TotalModelStoreBytes);
            }
            finally
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { await Task.WhenAny(serverTask, Task.Delay(1000)); } catch { }
                TryDeleteTempDir(tempRoot);
            }
        }

        // ==================== 2. Lookahead Window & Seek / Pause / Source Discard ====================

        [Fact]
        public void ComputeLookaheadWindow_Respects8To15sBounds_DurationCap_AndPauseSuspend()
        {
            Assert.Equal(8000, OfflineAsrRules.ClampLookaheadMs(2000));
            Assert.Equal(12000, OfflineAsrRules.ClampLookaheadMs(12000));
            Assert.Equal(15000, OfflineAsrRules.ClampLookaheadMs(25000));
            Assert.Equal(1, OfflineAsrRules.ClampInferenceThreads(0));
            Assert.Equal(3, OfflineAsrRules.ClampInferenceThreads(8));

            // Fresh start at 20s with 12s lookahead -> starts with 1.5s backfill (18.5s..32s).
            var wStart = OfflineAsrRules.ComputeLookaheadWindow(20000, 120000, 12000, -1, isPlaying: true, isPaused: false);
            Assert.True(wStart.ShouldDecode);
            Assert.False(wStart.ShouldThrottle);
            Assert.Equal(18500L, wStart.WindowStartMs);
            Assert.Equal(32000L, wStart.WindowEndMs);

            // Already decoded up to 31.8s (within 500ms wake margin of 32s) -> throttle!
            var wAhead = OfflineAsrRules.ComputeLookaheadWindow(20000, 120000, 12000, 31800, isPlaying: true, isPaused: false);
            Assert.False(wAhead.ShouldDecode);
            Assert.True(wAhead.ShouldThrottle);

            // Near end of video -> clamped to durationMs.
            var wTail = OfflineAsrRules.ComputeLookaheadWindow(115000, 120000, 15000, 115000, isPlaying: true, isPaused: false);
            Assert.True(wTail.ShouldDecode);
            Assert.Equal(120000L, wTail.WindowEndMs);

            // Paused -> suspend decoding immediately.
            var wPaused = OfflineAsrRules.ComputeLookaheadWindow(20000, 120000, 12000, 20000, isPlaying: false, isPaused: true);
            Assert.False(wPaused.ShouldDecode);
            Assert.True(wPaused.ShouldThrottle);
        }

        [Fact]
        public void EvaluatePlaybackTransition_AndGenerationGuard_DiscardStaleSeekAndSourceCues()
        {
            Assert.Equal(
                OfflineAsrSessionAction.CancelAndResetForSourceChange,
                OfflineAsrRules.EvaluatePlaybackTransition(true, false, 10000, 10100, 12000, true, true));

            Assert.Equal(
                OfflineAsrSessionAction.CancelAndRebuildForSeek,
                OfflineAsrRules.EvaluatePlaybackTransition(false, true, 10000, 10500, 12000, true, true));

            // Backward seek > 800ms triggers cancel & rebuild.
            Assert.Equal(
                OfflineAsrSessionAction.CancelAndRebuildForSeek,
                OfflineAsrRules.EvaluatePlaybackTransition(false, false, 20000, 18500, 12000, true, true));

            // Forward jump beyond lookahead + 2000ms triggers cancel & rebuild.
            Assert.Equal(
                OfflineAsrSessionAction.CancelAndRebuildForSeek,
                OfflineAsrRules.EvaluatePlaybackTransition(false, false, 20000, 40000, 12000, true, true));

            // Pause transition suspends lookahead.
            Assert.Equal(
                OfflineAsrSessionAction.PauseSuspend,
                OfflineAsrRules.EvaluatePlaybackTransition(false, false, 20000, 20050, 12000, true, false));

            var guard = new OfflineAsrGenerationGuard();
            int g1 = guard.BeginSession("m:111111111111111111111111");
            int e1 = guard.SeekEpoch;
            Assert.True(OfflineAsrRules.ShouldAcceptCue(guard, g1, e1, "m:111111111111111111111111", 1000, 2500, "Hello"));

            // After seek, old seekEpoch cues MUST be dropped immediately.
            int e2 = guard.AdvanceSeekEpoch();
            Assert.False(OfflineAsrRules.ShouldAcceptCue(guard, g1, e1, "m:111111111111111111111111", 1000, 2500, "Stale"));
            Assert.True(OfflineAsrRules.ShouldAcceptCue(guard, g1, e2, "m:111111111111111111111111", 45000, 47000, "Fresh"));

            // After source switch, old generation & media key MUST be dropped.
            int g2 = guard.BeginSession("m:222222222222222222222222");
            Assert.False(OfflineAsrRules.ShouldAcceptCue(guard, g1, e2, "m:111111111111111111111111", 45000, 47000, "Old video"));
            Assert.False(OfflineAsrRules.ShouldAcceptCue(guard, g2, guard.SeekEpoch, "m:222222222222222222222222", 2000, 1500, "Bad timing"));
            Assert.False(OfflineAsrRules.ShouldAcceptCue(guard, g2, guard.SeekEpoch, "m:222222222222222222222222", 1000, 2000, "   "));
        }

        // ==================== 3. VAD Segmentation & Transcript Cue Splitting ====================

        [Fact]
        public void SegmentSpeechFrames_SeparatesUtterances_IgnoresClicks_AndSplitsLongMonologue()
        {
            var cfg = new AsrVadConfig(); // 20ms/frame, onset=100ms, minSpeech=300ms, endSilence=420ms, maxUtterance=10000ms
            var frames = new List<float>();
            void AddFrames(int count, float rms) { for (int i = 0; i < count; i++) frames.Add(rms); }

            AddFrames(20, 0.002f); // 400ms silence
            AddFrames(2, 0.12f);   // 40ms transient click -> ignored (< onset 100ms)
            AddFrames(20, 0.002f); // 400ms silence
            AddFrames(45, 0.15f);  // 900ms speech #1
            AddFrames(35, 0.002f); // 700ms silence (> 420ms)
            AddFrames(50, 0.18f);  // 1000ms speech #2
            AddFrames(30, 0.002f); // 600ms silence

            var segs = OfflineAsrRules.SegmentSpeechFrames(frames, 5000L, cfg, flushEndOfStream: true);
            Assert.Equal(2, segs.Count);
            Assert.False(segs[0].ForcedSplit);
            Assert.False(segs[1].ForcedSplit);
            Assert.True(segs[0].StartMs >= 5000L && segs[0].EndMs > segs[0].StartMs);
            Assert.True(segs[1].StartMs > segs[0].StartMs && segs[1].EndMs > segs[1].StartMs);

            // Long continuous speech (13s) with an energy dip at ~8.6s must force-split under 10s cap.
            var longFrames = new List<float>();
            for (int i = 0; i < 425; i++) longFrames.Add(0.16f); // 8.5s
            for (int i = 0; i < 10; i++) longFrames.Add(0.025f); // 200ms dip
            for (int i = 0; i < 225; i++) longFrames.Add(0.16f); // 4.5s
            for (int i = 0; i < 30; i++) longFrames.Add(0.001f); // tail silence

            var longSegs = OfflineAsrRules.SegmentSpeechFrames(longFrames, 0L, cfg, flushEndOfStream: true);
            Assert.True(longSegs.Count >= 2);
            Assert.True(longSegs[0].ForcedSplit);
            Assert.True(longSegs[0].DurationMs <= 10200L);
        }

        [Fact]
        public void SanitizeAndSplitTranscript_CleansSenseVoiceTags_SplitsNaturally_AndMergesPreservingTranslation()
        {
            string clean = OfflineAsrRules.SanitizeAsrTranscript("<|zh|><|NEUTRAL|><|Speech|><|woitn|>  你好，世界！ ", out string lang);
            Assert.Equal("zh", lang);
            Assert.Equal("你好，世界！", clean);

            Assert.Equal("", OfflineAsrRules.SanitizeAsrTranscript("<|nospeech|><|BGM|>", out _));
            Assert.Equal("", OfflineAsrRules.SanitizeAsrTranscript("...！？", out _));

            string longSentence = "第一句讲述的是量子力学的基础原理，第二句解释了双缝干涉实验为何如此令人着迷，第三句补充了观测者在实验中的真正含义。";
            var cues = OfflineAsrRules.SplitUtteranceToSubtitleCues(longSentence, 10000L, 19000L, maxCjkUnits: 24, maxCueDurationMs: 4500L);
            Assert.True(cues.Count >= 2);
            Assert.Equal(10000L, cues[0].StartMs);
            Assert.Equal(19000L, cues[cues.Count - 1].EndMs);
            for (int i = 1; i < cues.Count; i++)
                Assert.True(cues[i].StartMs >= cues[i - 1].EndMs);

            // Merging overlapping cue preserves already-computed translation!
            var existing = new List<ParsedSubtitleCue>
            {
                new ParsedSubtitleCue { Id = "c1", StartMs = 1000, EndMs = 3000, Text = "Hello world", Translation = "你好世界" }
            };
            var incoming = new List<ParsedSubtitleCue>
            {
                new ParsedSubtitleCue { Id = "c1b", StartMs = 1050, EndMs = 3020, Text = "Hello world", Translation = "" },
                new ParsedSubtitleCue { Id = "c2", StartMs = 3500, EndMs = 5200, Text = "Second line", Translation = "" }
            };
            var merged = OfflineAsrRules.MergeIncrementalCues(existing, incoming);
            Assert.Equal(2, merged.Count);
            Assert.Equal("你好世界", merged[0].Translation);
            Assert.Equal("Second line", merged[1].Text);
        }

        // ==================== 4. Cache Key Privacy, Serialization & LRU Eviction ====================

        [Fact]
        public void BuildMediaCacheKey_StripsUrlSecrets_DifferentiatesModel_AndPersistsWithZeroLatencyReload()
        {
            string urlA = "https://cdn.example.com/movies/demo.mp4?token=SECRET_AAA&expires=111";
            string urlB = "https://cdn.example.com/movies/demo.mp4?token=SECRET_BBB&expires=999";

            string keyA = OfflineAsrRules.BuildMediaCacheKey(urlA, OfflineAsrRules.SenseVoiceSmallModelId, "auto");
            string keyB = OfflineAsrRules.BuildMediaCacheKey(urlB, OfflineAsrRules.SenseVoiceSmallModelId, "auto");
            string keyMoon = OfflineAsrRules.BuildMediaCacheKey(urlA, OfflineAsrRules.MoonshineTinyModelId, "auto");

            Assert.StartsWith("asr_", keyA);
            Assert.Equal(keyA, keyB);
            Assert.NotEqual(keyA, keyMoon);
            Assert.DoesNotContain("SECRET", keyA);
            Assert.DoesNotContain("example.com", keyA);

            string cacheDir = Path.Combine(Path.GetTempPath(), "abp-asr-cache-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new OfflineAsrCacheStore(cacheDir, maxCacheBytes: 64 * 1024, maxCacheEntries: 2);
                var doc = new OfflineAsrCacheDocument
                {
                    CacheKey = keyA,
                    NormalizedMediaKey = PerVideoSettingsRules.NormalizeMediaKey(urlA),
                    ModelId = OfflineAsrRules.SenseVoiceSmallModelId,
                    SourceLanguage = "ja",
                    TranslationLanguage = "zh-Hans",
                    DurationMs = 60000L,
                    Complete = true,
                    CoveredRanges = new List<OfflineAsrTimeRange>
                    {
                        new OfflineAsrTimeRange(0, 30000),
                        new OfflineAsrTimeRange(30200, 60000)
                    },
                    Cues = new List<ParsedSubtitleCue>
                    {
                        new ParsedSubtitleCue { Id = "asr-1000", StartMs = 1000, EndMs = 3200, Text = "こんにちは", Translation = "你好" }
                    }
                };
                Assert.True(store.Save(doc));
                Assert.True(store.Exists(keyA));
                Assert.True(store.TryLoadValidated(keyA, doc.NormalizedMediaKey, doc.ModelId, out var loaded));
                Assert.True(loaded.Complete);
                Assert.Equal("ja", loaded.SourceLanguage);
                Assert.Single(loaded.Cues);
                Assert.Equal("你好", loaded.Cues[0].Translation);
                // Gap <= 250ms merged into single full-duration covered range [0, 60000]
                Assert.Single(loaded.CoveredRanges);
                Assert.True(OfflineAsrRules.IsRangeCovered(loaded.CoveredRanges, 0, 60000));

                // Verify LRU entry cap evicts oldest entry while preserving newly written protected key.
                Thread.Sleep(25);
                var doc2 = new OfflineAsrCacheDocument { CacheKey = "asr_222222222222222222222222", ModelId = "m", Cues = doc.Cues };
                Assert.True(store.Save(doc2));
                Thread.Sleep(25);
                var doc3 = new OfflineAsrCacheDocument { CacheKey = "asr_333333333333333333333333", ModelId = "m", Cues = doc.Cues };
                Assert.True(store.Save(doc3));

                store.GetTotalDiskBytes(out int count);
                Assert.Equal(2, count);
                Assert.False(store.TryLoad(keyA, out _));
                Assert.True(store.TryLoad("asr_333333333333333333333333", out _));
            }
            finally
            {
                TryDeleteTempDir(cacheDir);
            }
        }

        // ==================== 5. Translation Parsing, Circuit Breaker & Timeout Degradation ====================

        [Fact]
        public void TranslationRules_ParseFreeAndCustomPayloads_AndDegradeCleanlyToOriginalOnly()
        {
            Assert.True(OfflineAsrRules.ValidateCustomEndpointUrl("https://api.example.com/v1/chat/completions", out string normHttps, out _));
            Assert.StartsWith("https://", normHttps);
            Assert.True(OfflineAsrRules.ValidateCustomEndpointUrl("http://" + string.Join(".", "192", "168", "1", "50") + ":5000/translate", out _, out _));
            Assert.False(OfflineAsrRules.ValidateCustomEndpointUrl("ftp://invalid.local/api", out _, out _));
            Assert.False(OfflineAsrRules.ValidateCustomEndpointUrl("", out _, out _));

            string googleJson = "[[[\"你好，\",\"Hello, \",null,null,10],[\"世界\",\"world\",null,null,10]],null,\"en\"]";
            Assert.True(OfflineAsrRules.TryParseFreeWebTranslateResponse(googleJson, out string freeOut));
            Assert.Equal("你好，世界", freeOut);

            string mmUrl = OfflineAsrRules.BuildMyMemoryTranslateUrl("Hello world", "", "zh-Hans");
            Assert.StartsWith("https://api.mymemory.translated.net/get?", mmUrl);
            Assert.Contains("langpair=en%7Czh-CN", mmUrl);
            Assert.Equal("", OfflineAsrRules.BuildMyMemoryTranslateUrl("你好世界", "zh", "zh-Hans"));
            Assert.Equal("ja", OfflineAsrRules.InferFreeTranslateSourceLang("こんにちは世界", "auto", "zh-Hans"));
            Assert.Equal("ko", OfflineAsrRules.InferFreeTranslateSourceLang("안녕하세요", "", "zh-Hans"));

            // Regression: SenseVoice orphaned leading tag remnants ("en|>|", "zh|>|", "|>|") from legacy pipe-split caches.
            Assert.Equal("Welcome to AB Player.", OfflineAsrRules.SanitizeAsrTranscript("en|>|Welcome to AB Player.", out string remEn));
            Assert.Equal("en", remEn);
            Assert.Equal("确认旧字幕会立即清空。", OfflineAsrRules.SanitizeAsrTranscript("zh|>|确认旧字幕会立即清空。", out string remZh));
            Assert.Equal("zh", remZh);
            Assert.Equal("", OfflineAsrRules.SanitizeAsrTranscript("nospeech|>|", out _));
            Assert.Equal("Hello world", OfflineAsrRules.SanitizeAsrTranscript("|>|Hello world", out _));
            Assert.Equal("A |> B", OfflineAsrRules.SanitizeAsrTranscript("A |> B", out _));

            // Regression: SenseVoice emits bracketed tags like "<|en|>" / "<|zh|>" / "<|nospeech|>".
            Assert.Equal("en", OfflineAsrRules.NormalizeAsrLanguageCode("<|en|>"));
            Assert.Equal("zh-CN", OfflineAsrRules.NormalizeAsrLanguageCode("<|zh|>"));
            Assert.Equal("zh-TW", OfflineAsrRules.NormalizeAsrLanguageCode("<|yue|>"));
            Assert.Equal("en", OfflineAsrRules.NormalizeAsrLanguageCode("<|en|><|NEUTRAL|><|Speech|>"));
            Assert.Equal("", OfflineAsrRules.NormalizeAsrLanguageCode("<|nospeech|>"));
            Assert.Equal("", OfflineAsrRules.NormalizeAsrLanguageCode("<|emo_unknown|>"));
            string taggedUrl = OfflineAsrRules.BuildMyMemoryTranslateUrl("Welcome to the offline speech recognition test.", "<|en|>", "zh-Hans");
            Assert.Contains("langpair=en%7Czh-CN", taggedUrl);
            Assert.DoesNotContain("%3C", taggedUrl);
            Assert.Equal("", OfflineAsrRules.BuildMyMemoryTranslateUrl("你好世界", "<|zh|>", "zh-Hans"));
            Assert.Equal("en", OfflineAsrRules.InferFreeTranslateSourceLang("Hello world", "<|nospeech|>", "zh-Hans"));
            string longText = new string('a', 600);
            string clampedUrl = OfflineAsrRules.BuildMyMemoryTranslateUrl(longText, "<|en|>", "zh-Hans");
            Assert.True(clampedUrl.Length < 540);

            string mmJson = "{\"responseData\":{\"translatedText\":\"\\u6b22\\u8fce\\u53c2\\u52a0\\u79bb\\u7ebf\\u8bed\\u97f3\\u8bc6\\u522b\\u6d4b\\u8bd5\\u3002\",\"match\":0.99},\"quotaFinished\":null,\"mtLangSupported\":null,\"responseDetails\":\"\",\"responseStatus\":200,\"responderId\":null,\"exception_code\":null,\"matches\":[{\"id\":\"1\",\"segment\":\"Welcome\",\"translation\":\"\\u6b22\\u8fce\"}]}";
            Assert.True(OfflineAsrRules.TryParseFreeWebTranslateResponse(mmJson, out string mmOut));
            Assert.Equal("欢迎参加离线语音识别测试。", mmOut);
            Assert.False(OfflineAsrRules.TryParseMyMemoryTranslateResponse(
                "{\"responseData\":{\"translatedText\":\"MYMEMORY WARNING: YOU USED ALL AVAILABLE FREE TRANSLATIONS\"},\"quotaFinished\":true,\"responseStatus\":429}",
                out _));

            string openAiJson = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"欢迎来到太空影院\"}}]}";
            Assert.True(OfflineAsrRules.TryParseCustomTranslateResponse(openAiJson, out string openAiOut));
            Assert.Equal("欢迎来到太空影院", openAiOut);

            string libreJson = "{\"translatedText\":\"离线字幕已就绪\"}";
            Assert.True(OfflineAsrRules.TryParseCustomTranslateResponse(libreJson, out string libreOut));
            Assert.Equal("离线字幕已就绪", libreOut);

            // Fallback guarantees original cue is NEVER lost on translation timeout/error.
            var orig = new ParsedSubtitleCue { Id = "c1", StartMs = 0, EndMs = 2000, Text = "Original line" };
            var degraded = OfflineAsrRules.ApplyTranslationOrFallback(orig, "partial", translationSucceeded: false);
            Assert.Equal("Original line", degraded.Text);
            Assert.Equal("", degraded.Translation);

            var sameText = OfflineAsrRules.ApplyTranslationOrFallback(orig, "original line", translationSucceeded: true);
            Assert.Equal("", sameText.Translation);

            var bilingual = OfflineAsrRules.ApplyTranslationOrFallback(orig, "原文翻译", translationSucceeded: true);
            Assert.Equal("Original line", bilingual.Text);
            Assert.Equal("原文翻译", bilingual.Translation);

            // Circuit breaker trips on 3 consecutive timeouts and recovers after cooldown.
            var cb = new OfflineAsrTranslationCircuitBreaker(failureThreshold: 3);
            Assert.True(cb.CanAttempt(1000L));
            Assert.False(cb.RecordFailure(1000L));
            Assert.False(cb.RecordFailure(2000L));
            Assert.True(cb.RecordFailure(3000L));
            Assert.False(cb.CanAttempt(10000L));
            Assert.True(cb.CanAttempt(20000L));
            cb.RecordSuccess();
            Assert.Equal(0, cb.ConsecutiveFailures);
        }

        // ==================== 6. Regression Tests (Post-Review Hardening) ====================

        [Fact]
        public void ComputeLookaheadWindow_DoesNotThrottleFinal500MsBeforeEof()
        {
            // P1-02: When decodedUpToMs is within 500ms of durationMs, must still allow decoding to reach EOF.
            var wFinal = OfflineAsrRules.ComputeLookaheadWindow(118000, 120000, 12000, 119600, isPlaying: true, isPaused: false);
            Assert.True(wFinal.ShouldDecode);
            Assert.False(wFinal.ShouldThrottle);
            Assert.Equal(120000L, wFinal.WindowEndMs);

            // Once decodedUpToMs reaches durationMs, throttle/stop cleanly.
            var wDone = OfflineAsrRules.ComputeLookaheadWindow(118000, 120000, 12000, 120000, isPlaying: true, isPaused: false);
            Assert.False(wDone.ShouldDecode);
            Assert.True(wDone.ShouldThrottle);
        }

        [Fact]
        public void CacheValidation_RejectsBadSchemaVersion_IdentityMismatch_AndGapComplete()
        {
            // P1-05: Strict schema version equality.
            string badVerJson = "{\"version\":999,\"cacheKey\":\"asr_abc\",\"modelId\":\"m\",\"complete\":true,\"durationMs\":60000,\"coveredRanges\":[[0,60000]],\"cues\":[]}";
            Assert.False(OfflineAsrRules.TryDeserializeCacheJson(badVerJson, out _));

            // P1-05: Identity mismatch rejected; gap > 250ms clears bogus Complete=true.
            var doc = new OfflineAsrCacheDocument
            {
                Version = OfflineAsrRules.CacheSchemaVersion,
                CacheKey = "asr_1111",
                NormalizedMediaKey = "https://demo.invalid/v1",
                ModelId = OfflineAsrRules.SenseVoiceSmallModelId,
                DurationMs = 60000L,
                Complete = true,
                CoveredRanges = new List<OfflineAsrTimeRange>
                {
                    new OfflineAsrTimeRange(0, 20000),
                    new OfflineAsrTimeRange(21500, 60000) // 1500ms uncovered gap!
                }
            };
            Assert.False(OfflineAsrRules.ValidateCacheDocument(doc, "asr_other", "https://demo.invalid/v1", doc.ModelId));
            Assert.False(OfflineAsrRules.ValidateCacheDocument(doc, "asr_1111", "https://demo.invalid/v1", OfflineAsrRules.MoonshineTinyModelId));
            Assert.True(OfflineAsrRules.ValidateCacheDocument(doc, "asr_1111", "https://demo.invalid/v1", doc.ModelId));
            Assert.False(doc.Complete);
            Assert.Equal(2, doc.CoveredRanges.Count);

            // Empty NormalizedMediaKey must be rejected when expected media identity is non-empty (P1-05).
            var emptyMediaDoc = new OfflineAsrCacheDocument
            {
                Version = OfflineAsrRules.CacheSchemaVersion,
                CacheKey = "asr_2222",
                NormalizedMediaKey = "",
                ModelId = doc.ModelId,
                DurationMs = 60000L,
                Complete = true,
                CoveredRanges = new List<OfflineAsrTimeRange> { new OfflineAsrTimeRange(0, 60000) }
            };
            Assert.False(OfflineAsrRules.ValidateCacheDocument(emptyMediaDoc, "asr_2222", "m:expected", doc.ModelId));

            // Unknown duration (0ms) must NEVER stay Complete=true from arbitrary partial ranges (P1-05).
            var unknownDurDoc = new OfflineAsrCacheDocument
            {
                Version = OfflineAsrRules.CacheSchemaVersion,
                CacheKey = "asr_3333",
                NormalizedMediaKey = "m:expected",
                ModelId = doc.ModelId,
                DurationMs = 0L,
                Complete = true,
                CoveredRanges = new List<OfflineAsrTimeRange> { new OfflineAsrTimeRange(6000, 7000) }
            };
            Assert.True(OfflineAsrRules.ValidateCacheDocument(unknownDurDoc, "asr_3333", "m:expected", doc.ModelId));
            Assert.False(unknownDurDoc.Complete);
        }

        [Fact]
        public void BuildMediaCacheKey_PreservesIdentityQueryParams_WhileStrippingSecrets()
        {
            // P1-07: Distinct ?id=1 vs ?id=2, ?videoId=1 vs ?videoId=2, and case-sensitive ?id=AbC vs ?id=abc must never collide,
            // while ephemeral tokens/signatures strip cleanly.
            string k1a = OfflineAsrRules.BuildMediaCacheKey("https://stream.example.com/watch?id=101&token=SECRET_A&expires=111", OfflineAsrRules.SenseVoiceSmallModelId, "auto");
            string k1b = OfflineAsrRules.BuildMediaCacheKey("https://stream.example.com/watch?expires=999&id=101&token=SECRET_B", OfflineAsrRules.SenseVoiceSmallModelId, "auto");
            string k2 = OfflineAsrRules.BuildMediaCacheKey("https://stream.example.com/watch?id=202&token=SECRET_A", OfflineAsrRules.SenseVoiceSmallModelId, "auto");
            string kVid1 = OfflineAsrRules.BuildMediaCacheKey("https://stream.example.com/watch?videoId=1", OfflineAsrRules.SenseVoiceSmallModelId, "auto");
            string kVid2 = OfflineAsrRules.BuildMediaCacheKey("https://stream.example.com/watch?videoId=2", OfflineAsrRules.SenseVoiceSmallModelId, "auto");
            string kCaseUpper = OfflineAsrRules.BuildMediaCacheKey("https://stream.example.com/watch?id=AbC", OfflineAsrRules.SenseVoiceSmallModelId, "auto");
            string kCaseLower = OfflineAsrRules.BuildMediaCacheKey("https://stream.example.com/watch?id=abc", OfflineAsrRules.SenseVoiceSmallModelId, "auto");

            Assert.Equal(k1a, k1b);
            Assert.NotEqual(k1a, k2);
            Assert.NotEqual(kVid1, kVid2);
            Assert.NotEqual(kCaseUpper, kCaseLower);
        }

        [Fact]
        public void MergeIncrementalCues_PreservesAdjacentShortUtterances()
        {
            // P2-05: Adjacent short cues [1000,1300] "Yes" and [1300,1600] "No" must BOTH survive merge.
            var existing = new List<ParsedSubtitleCue>
            {
                new ParsedSubtitleCue { Id = "c1", StartMs = 1000, EndMs = 1300, Text = "Yes" }
            };
            var incoming = new List<ParsedSubtitleCue>
            {
                new ParsedSubtitleCue { Id = "c2", StartMs = 1300, EndMs = 1600, Text = "No" }
            };
            var merged = OfflineAsrRules.MergeIncrementalCues(existing, incoming);
            Assert.Equal(2, merged.Count);
            Assert.Equal("Yes", merged[0].Text);
            Assert.Equal("No", merged[1].Text);
        }

        [Fact]
        public void TranslationOriginAndApiKeyGuard_AllowsHttpsAndLanHttp_RejectsPublicCleartextHttp()
        {
            // P1-12: HTTPS and LAN/loopback HTTP allow API keys; public cleartext HTTP rejects API keys.
            Assert.True(OfflineAsrRules.TryExtractHttpOrigin("https://Api.Example.com/v1/chat", out string origin));
            Assert.Equal("https://api.example.com:443", origin);

            Assert.True(OfflineAsrRules.IsApiKeyAllowedForEndpoint("https://api.example.com/v1/chat/completions", out _));
            Assert.True(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://" + string.Join(".", "192", "168", "1", "50") + ":5000/translate", out _));
            Assert.True(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://" + string.Join(".", "10", "0", "0", "5") + ":5000/translate", out _));
            Assert.True(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://" + string.Join(".", "172", "16", "0", "2") + ":5000/translate", out _));
            Assert.True(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://127.0.0.1:8080/translate", out _));
            Assert.True(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://localhost:8080/translate", out _));
            Assert.False(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://public-api.example.com/v1/translate", out string err));
            Assert.False(string.IsNullOrEmpty(err));
            // Spoofed private-IP-prefix hostnames MUST be rejected (P1-12)!
            Assert.False(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://10.example.invalid/translate", out _));
            Assert.False(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://192.168.example.invalid/translate", out _));
            Assert.False(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://127.example.invalid/translate", out _));
            Assert.False(OfflineAsrRules.IsApiKeyAllowedForEndpoint("http://172.16.example.invalid/translate", out _));
        }

        [Fact]
        public void TryParseContentRangeStart_ValidatesHttp206ContentRangeHeader()
        {
            // P2-09
            Assert.True(OfflineAsrRules.TryParseContentRangeStart("bytes 49152-131071/131072", out long start));
            Assert.Equal(49152L, start);
            Assert.False(OfflineAsrRules.TryParseContentRangeStart("bytes */131072", out _));
            Assert.False(OfflineAsrRules.TryParseContentRangeStart("", out _));
            Assert.False(OfflineAsrRules.TryParseContentRangeStart("items 0-10/20", out _));
        }

        [Fact]
        public async Task ModelStore_RevokesMarkerOnEqualLengthCorruption_AndRecoversOnMismatched206ContentRange()
        {
            // P1-14 + P2-09: Equal-length corruption revokes verified marker so IsModelInstalled=false and re-download repairs it;
            // mismatched Content-Range on first HTTP 206 triggers safe restart from zero.
            string tempRoot = Path.Combine(Path.GetTempPath(), "abp-asr-regress-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            byte[] fileBytes = new byte[64 * 1024];
            for (int i = 0; i < fileBytes.Length; i++) fileBytes[i] = (byte)((i * 19 + 7) & 0xFF);
            string goodSha = OfflineAsrRules.ComputeSha256Hex(fileBytes);

            int port = AllocateFreeTcpPort();
            string prefix = "http://127.0.0.1:" + port + "/";
            int bad206Served = 0;

            using var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();

            using var cts = new CancellationTokenSource();
            var serverTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = listener.GetContext(); }
                    catch { break; }
                    try
                    {
                        string rangeHdr = ctx.Request.Headers["Range"];
                        if (!string.IsNullOrEmpty(rangeHdr) && Interlocked.Increment(ref bad206Served) == 1)
                        {
                            // Deliberately respond with mismatched Content-Range start (0 instead of requested offset).
                            ctx.Response.StatusCode = 206;
                            ctx.Response.ContentLength64 = fileBytes.Length;
                            ctx.Response.AddHeader("Content-Range", "bytes 0-" + (fileBytes.Length - 1) + "/" + fileBytes.Length);
                            ctx.Response.OutputStream.Write(fileBytes, 0, fileBytes.Length);
                            ctx.Response.Close();
                            continue;
                        }
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentLength64 = fileBytes.Length;
                        ctx.Response.OutputStream.Write(fileBytes, 0, fileBytes.Length);
                        ctx.Response.Close();
                    }
                    catch { }
                }
            });

            try
            {
                var manifest = new OfflineAsrModelManifest
                {
                    ModelId = "test-repair",
                    DisplayName = "Test Repair",
                    EngineKind = OfflineAsrEngineKind.SenseVoice,
                    Files = new List<OfflineAsrModelFileSpec>
                    {
                        new OfflineAsrModelFileSpec("model.int8.onnx", prefix + "model.bin", "", fileBytes.Length, goodSha)
                    }
                };
                var store = new OfflineAsrModelStore(tempRoot, new[] { manifest });

                // Seed a partial file so client requests Range, receives bogus Content-Range on attempt 1, resets & succeeds on attempt 2!
                string modelDir = store.GetModelDirectory("test-repair");
                Directory.CreateDirectory(modelDir);
                File.WriteAllBytes(Path.Combine(modelDir, "model.int8.onnx.part"), new byte[16 * 1024]);

                Assert.True(store.StartDownload("test-repair"));
                await store.WaitForDownloadAsync("test-repair", 8000);
                Assert.True(bad206Served >= 1);
                Assert.True(store.IsModelInstalled("test-repair"));
                Assert.True(store.VerifyInstalledModelIntegrity("test-repair", out _));

                // Corrupt one byte in-place (preserving exact length!) -> integrity check MUST fail AND revoke marker!
                string installedPath = Path.Combine(modelDir, "model.int8.onnx");
                byte[] corrupted = File.ReadAllBytes(installedPath);
                corrupted[100] ^= 0xFF;
                File.WriteAllBytes(installedPath, corrupted);

                Assert.False(store.VerifyInstalledModelIntegrity("test-repair", out _));
                Assert.False(store.IsModelInstalled("test-repair"));

                // Re-downloading must repair the corrupted file cleanly.
                Assert.True(store.StartDownload("test-repair"));
                await store.WaitForDownloadAsync("test-repair", 8000);
                Assert.True(store.IsModelInstalled("test-repair"));
                Assert.True(store.VerifyInstalledModelIntegrity("test-repair", out _));
            }
            finally
            {
                cts.Cancel();
                try { listener.Stop(); } catch { }
                try { await Task.WhenAny(serverTask, Task.Delay(1000)); } catch { }
                TryDeleteTempDir(tempRoot);
            }
        }

        static int AllocateFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        const uint FoDelete = 0x0003;
        const ushort FofSilent = 0x0004;
        const ushort FofNoConfirmation = 0x0010;
        const ushort FofAllowUndo = 0x0040;
        const ushort FofNoErrorUi = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ShFileOpStruct64
        {
            public IntPtr hwnd;
            public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
            public ushort fFlags;
            public int fAnyOperationsAborted;
            public IntPtr hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
        static extern int SHFileOperation64(ref ShFileOpStruct64 fileOp);

        [Fact]
        public void ResolveAdaptiveBudget_EnforcesQuest3AndQuest2DowngradeGuards()
        {
            // Quest 3 nominal 2D: capped at 2 threads (even if model recommends 3) & 12s lookahead
            var q3Normal = OfflineAsrRules.ResolveAdaptiveBudget(
                isPicoSpacePro: false, isQuest2OrLower: false,
                modelRecommendedThreads: 3, requestedLookaheadMs: 15_000,
                onDevice3DActive: false, onDeviceVfiActive: false, thermalThrottled: false, highLoad4k60: false);
            Assert.Equal(2, q3Normal.Threads);
            Assert.Equal(OfflineAsrRules.DefaultLookaheadMs, q3Normal.LookaheadMs);
            Assert.False(q3Normal.ShouldPauseLookahead);

            // Quest 3 CPU 2D->3D active: steps down to 1 thread + 8s lookahead
            var q3With3d = OfflineAsrRules.ResolveAdaptiveBudget(
                isPicoSpacePro: false, isQuest2OrLower: false,
                modelRecommendedThreads: 2, requestedLookaheadMs: 12_000,
                onDevice3DActive: true, onDeviceVfiActive: false, thermalThrottled: false, highLoad4k60: false);
            Assert.Equal(1, q3With3d.Threads);
            Assert.Equal(OfflineAsrRules.MinLookaheadMs, q3With3d.LookaheadMs);
            Assert.False(q3With3d.ShouldPauseLookahead);
            Assert.Contains("3D", q3With3d.DowngradeNote);

            // Quest 3 VFI active: steps down to 1 thread + 8s lookahead
            var q3WithVfi = OfflineAsrRules.ResolveAdaptiveBudget(
                isPicoSpacePro: false, isQuest2OrLower: false,
                modelRecommendedThreads: 2, requestedLookaheadMs: 12_000,
                onDevice3DActive: false, onDeviceVfiActive: true, thermalThrottled: false, highLoad4k60: false);
            Assert.Equal(1, q3WithVfi.Threads);
            Assert.Equal(OfflineAsrRules.MinLookaheadMs, q3WithVfi.LookaheadMs);
            Assert.False(q3WithVfi.ShouldPauseLookahead);

            // Quest 3 CPU 2D->3D + thermal throttling: pauses live lookahead to protect frame pacing
            var q3Hot3d = OfflineAsrRules.ResolveAdaptiveBudget(
                isPicoSpacePro: false, isQuest2OrLower: false,
                modelRecommendedThreads: 2, requestedLookaheadMs: 12_000,
                onDevice3DActive: true, onDeviceVfiActive: false, thermalThrottled: true, highLoad4k60: false);
            Assert.Equal(1, q3Hot3d.Threads);
            Assert.True(q3Hot3d.ShouldPauseLookahead);

            // Quest 2: always 1 thread, 8s lookahead, pauses on 3D or thermal
            var q2 = OfflineAsrRules.ResolveAdaptiveBudget(
                isPicoSpacePro: false, isQuest2OrLower: true,
                modelRecommendedThreads: 2, requestedLookaheadMs: 12_000,
                onDevice3DActive: false, onDeviceVfiActive: false, thermalThrottled: false, highLoad4k60: false);
            Assert.Equal(1, q2.Threads);
            Assert.Equal(OfflineAsrRules.MinLookaheadMs, q2.LookaheadMs);
            Assert.False(q2.ShouldPauseLookahead);
            var q2Hot = OfflineAsrRules.ResolveAdaptiveBudget(
                isPicoSpacePro: false, isQuest2OrLower: true,
                modelRecommendedThreads: 2, requestedLookaheadMs: 12_000,
                onDevice3DActive: false, onDeviceVfiActive: false, thermalThrottled: true, highLoad4k60: false);
            Assert.True(q2Hot.ShouldPauseLookahead);

            // PICO Space Pro retains full 3-thread / 15s budget when cool
            var pico = OfflineAsrRules.ResolveAdaptiveBudget(
                isPicoSpacePro: true, isQuest2OrLower: false,
                modelRecommendedThreads: 3, requestedLookaheadMs: 15_000,
                onDevice3DActive: true, onDeviceVfiActive: true, thermalThrottled: false, highLoad4k60: true);
            Assert.Equal(3, pico.Threads);
            Assert.Equal(15_000, pico.LookaheadMs);
            Assert.False(pico.ShouldPauseLookahead);
        }

        [Fact]
        public void MergeIncrementalCues_FourThousandCuesDeduplicatesAndSortsFast()
        {
            var raw = new List<ParsedSubtitleCue>(4020);
            for (int i = 0; i < 4000; i++)
            {
                long start = i * 1800L;
                raw.Add(new ParsedSubtitleCue
                {
                    Id = $"c{i}",
                    StartMs = start,
                    EndMs = start + 1500L,
                    Text = $"Line {i}",
                    Translation = i % 2 == 0 ? $"译文 {i}" : ""
                });
            }
            // Add duplicates (sameId and strong-overlap) to verify dedup + translation preservation.
            raw.Add(new ParsedSubtitleCue { Id = "c100", StartMs = 100 * 1800L, EndMs = 100 * 1800L + 1500L, Text = "Line 100", Translation = "" });
            raw.Add(new ParsedSubtitleCue { Id = "", StartMs = 200 * 1800L + 50L, EndMs = 200 * 1800L + 1480L, Text = "Line 200", Translation = "" });

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var merged = OfflineAsrRules.MergeIncrementalCues(null, raw);
            sw.Stop();

            Assert.Equal(4000, merged.Count);
            Assert.Equal("译文 100", merged[100].Translation);
            Assert.Equal("译文 200", merged[200].Translation);
            Assert.True(sw.ElapsedMilliseconds < 500, $"Expected fast O(n log n) merge, took {sw.ElapsedMilliseconds}ms");
        }

        static void TryDeleteTempDir(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return;
                if (OperatingSystem.IsWindows() && IntPtr.Size == 8)
                {
                    var op = new ShFileOpStruct64
                    {
                        wFunc = FoDelete,
                        pFrom = Path.GetFullPath(path) + "\0\0",
                        fFlags = FofAllowUndo | FofSilent | FofNoConfirmation | FofNoErrorUi
                    };
                    int rc = SHFileOperation64(ref op);
                    if (rc != 0 || op.fAnyOperationsAborted != 0)
                        Console.Error.WriteLine("[OfflineAsrRulesTests] Recycle bin returned rc=" + rc + " for " + path);
                }
            }
            catch { }
        }
    }
}
