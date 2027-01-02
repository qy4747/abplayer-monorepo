using Xunit;
using ABPlayer;

namespace PlaybackRules.Tests
{
    public sealed class VideoEnhanceTests
    {
        [Theory]
        [InlineData(720, 1280, VideoSuperResMode.Auto, VideoEnhanceRoute.OnDeviceSgsr)]
        [InlineData(1080, 1920, VideoSuperResMode.Auto, VideoEnhanceRoute.OnDeviceSgsr)]
        [InlineData(1080, 1920, VideoSuperResMode.Anime, VideoEnhanceRoute.OnDeviceAnimeCnn)]
        [InlineData(1080, 1920, VideoSuperResMode.Off, VideoEnhanceRoute.Off)]
        [InlineData(1440, 2560, VideoSuperResMode.Auto, VideoEnhanceRoute.Off)]
        public void PicoRotatesItsFlatSrBudgetWithTheSource(int w, int h, VideoSuperResMode mode, VideoEnhanceRoute expected)
        {
            var input = new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                SourceWidth = h, SourceHeight = w, SourceFps = 30, SrPreference = mode
            };
            Assert.Equal(expected, VideoEnhanceRules.Evaluate(input).SrRoute);
            input.SourceWidth = w;
            input.SourceHeight = h;
            Assert.Equal(expected, VideoEnhanceRules.Evaluate(input).SrRoute);
            input.OutputEyeWidth = 1080;
            input.OutputEyeHeight = 1920;
            Assert.Equal(w == 720 ? expected : VideoEnhanceRoute.Off, VideoEnhanceRules.Evaluate(input).SrRoute);
        }

        [Theory]
        [InlineData(-1, "等待画面确认")]
        [InlineData(0, "原画直出")]
        [InlineData(1, "端侧超分")]
        [InlineData(4, "端侧锐化 RCAS")]
        [InlineData(8, "端侧 90帧")]
        [InlineData(12, "端侧锐化 RCAS · 端侧 90帧")]
        [InlineData(16, "端侧锐化")]
        [InlineData(17, "SGSR + 锐化")]
        [InlineData(18, "Anime4K + 锐化")]
        [InlineData(24, "端侧锐化 · 端侧 90帧")]
        public void BadgeReflectsDisplaySwapWithoutChangingRequestedRoute(int flags, string expected)
        {
            var d = new VideoEnhanceDecision {
                OnDeviceVfi = OnDeviceVfiMode.FullRefresh, VfiRoute = VideoVfiRoute.OnDeviceFull,
                OnDeviceSrMode = OnDeviceSrShaderMode.SgsrV1, RecommendedDisplayHz = 90
            };
            VideoEnhanceRules.ApplyRenderedStatus(d, flags, false, 90);
            Assert.Equal(expected, d.ActiveBadge);
            Assert.Equal(OnDeviceSrShaderMode.SgsrV1, d.OnDeviceSrMode);
            Assert.Equal(VideoVfiRoute.OnDeviceFull, d.VfiRoute);
        }

        [Fact]
        public void Pico3DChecksVfiLimitBeforeSelectionAndKeepsThe2DPreference()
        {
            var input = new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                SourceWidth = 3840, SourceHeight = 2160, SourceFps = 24, IsOnDevice3DActive = true
            };
            var blocked = VideoEnhanceRules.Evaluate(input);
            Assert.True(blocked.OnDeviceVfiBlocked);
            Assert.Contains("1440p", blocked.StatusReason);
            Assert.Equal(0f, blocked.RecommendedDisplayHz);
            input.VfiPreference = VideoFrameInterpMode.OnDevice;
            Assert.Equal(VideoVfiRoute.Off, VideoEnhanceRules.Evaluate(input).VfiRoute);
            input.IsOnDevice3DActive = false;
            var mono = VideoEnhanceRules.Evaluate(input);
            Assert.False(mono.OnDeviceVfiBlocked);
            Assert.Equal(VideoVfiRoute.OnDeviceFull, mono.VfiRoute);
            Assert.Equal(90f, mono.RecommendedDisplayHz);
            input.IsOnDevice3DActive = true;
            input.SourceWidth = 2560;
            input.SourceHeight = 1440;
            var allowed = VideoEnhanceRules.Evaluate(input);
            Assert.False(allowed.OnDeviceVfiBlocked);
            Assert.Equal(VideoVfiRoute.OnDeviceFull, allowed.VfiRoute);
            Assert.DoesNotContain("RCAS", allowed.StatusReason);
        }

        [Theory]
        [InlineData(VideoSuperResMode.Auto, 8, "端侧 90帧")]
        [InlineData(VideoSuperResMode.Anime, 24, "端侧锐化 · 端侧 90帧")]
        public void Pico3DTracksContinuousEffectsAcrossOriginalAndSynthesizedFrames(
            VideoSuperResMode preference, int flags, string expected)
        {
            var input = new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                SourceWidth = 1920, SourceHeight = 1080, SourceFps = 24,
                IsOnDevice3DActive = true, SrPreference = preference
            };
            var direct = VideoEnhanceRules.Evaluate(input);
            Assert.True(direct.IsPico3D);
            Assert.Equal(OnDeviceSrShaderMode.Off, direct.OnDeviceSrMode);
            Assert.Equal("原画直出", direct.ActiveBadge);
            input.VfiPreference = VideoFrameInterpMode.OnDevice;
            var original = VideoEnhanceRules.Evaluate(input);
            Assert.Equal(VideoEnhanceRoute.Off, original.SrRoute);
            Assert.True(original.OnDeviceSrStrength > 0f);
            VideoEnhanceRules.ApplyRenderedStatus(original, flags, false, 90);
            var synthesized = VideoEnhanceRules.Evaluate(input);
            VideoEnhanceRules.ApplyRenderedStatus(synthesized, flags | 4, false, 90);
            Assert.Equal(original.VfiRoute, original.RenderedVfiRoute);
            Assert.Equal((flags & 16) != 0, synthesized.RenderedSharpen);
            Assert.Equal(expected, original.ActiveBadge);
            Assert.Contains("RCAS", original.StatusReason);
            Assert.True(original.Matches(synthesized));
            VideoEnhanceRules.ApplyRenderedStatus(synthesized, 0, false, 90);
            Assert.Equal(VideoVfiRoute.Off, synthesized.RenderedVfiRoute);
            Assert.False(synthesized.RenderedSharpen);
            Assert.Equal("原画直出", synthesized.ActiveBadge);
            Assert.Contains("未使用端侧补帧", synthesized.StatusReason);
            input.IsOnDevice3DActive = false;
            Assert.Equal(VideoEnhanceRoute.OnDeviceSgsr, VideoEnhanceRules.Evaluate(input).SrRoute);
            input.VfiPreference = VideoFrameInterpMode.Off;
            Assert.Equal(preference == VideoSuperResMode.Anime ? VideoEnhanceRoute.OnDeviceAnimeCnn :
                VideoEnhanceRoute.OnDeviceSgsr, VideoEnhanceRules.Evaluate(input).SrRoute);
        }

        [Fact]
        public void PcVfiUsesAutoUntilAnime4KCanResume()
        {
            var input = new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                Pc = new PcEnhanceCapabilities { Available = true, SupportsSr = true, SupportsVfi = true },
                SourceWidth = 1280, SourceHeight = 720, SourceFps = 24, IsPcLocalSource = true,
                SrPreference = VideoSuperResMode.Anime, VfiPreference = VideoFrameInterpMode.PcAi
            };
            var pc = VideoEnhanceRules.Evaluate(input);
            Assert.Equal(VideoVfiRoute.PcRealtime, pc.VfiRoute);
            Assert.Equal("auto", pc.PcSrMode);
            VideoEnhanceRules.ApplyRenderedStatus(pc, 0, false, 90);
            Assert.Equal(VideoVfiRoute.Off, pc.RenderedVfiRoute);
            VideoEnhanceRules.ApplyRenderedStatus(pc, 0, true, 90);
            Assert.Equal(VideoVfiRoute.PcRealtime, pc.RenderedVfiRoute);
            input.VfiPreference = VideoFrameInterpMode.Off;
            Assert.Equal("anime", VideoEnhanceRules.Evaluate(input).PcSrMode);
        }

        [Fact]
        public void PcBadgeWaitsForCommitAndAnimeFallbackReportsActualPrepass()
        {
            var d = new VideoEnhanceDecision {
                SrRoute = VideoEnhanceRoute.PcRealtime, WantPcEnhanceSession = true, PcRequestTargetHeight = 1440
            };
            VideoEnhanceRules.ApplyRenderedStatus(d, 4, false, 90);
            Assert.Equal(VideoEnhanceRoute.Off, d.RenderedSrRoute);
            Assert.Equal("端侧锐化 RCAS", d.ActiveBadge);
            Assert.Contains("准备", d.StatusReason);
            VideoEnhanceRules.ApplyRenderedStatus(d, 0, true, 90);
            Assert.Equal(VideoEnhanceRoute.PcRealtime, d.RenderedSrRoute);
            Assert.Equal("PC AI 1440p", d.ActiveBadge);
            d = new VideoEnhanceDecision {
                OnDeviceSrMode = OnDeviceSrShaderMode.AnimeLumaCnn, OnDeviceAnimeTier = Anime4kTier.Medium
            };
            VideoEnhanceRules.ApplyRenderedStatus(d, 2, false, 90);
            Assert.Equal(VideoEnhanceRoute.OnDeviceAnimeCnn, d.RenderedSrRoute);
            Assert.Equal("端侧 Anime4K (M)", d.ActiveBadge);
            VideoEnhanceRules.ApplyRenderedStatus(d, 4, false, 90);
            Assert.Equal(VideoEnhanceRoute.Off, d.RenderedSrRoute);
            Assert.DoesNotContain("Anime4K", d.ActiveBadge);
            Assert.Contains("回退", d.StatusReason);
            VideoEnhanceRules.ApplyRenderedStatus(d, 1, false, 90);
            Assert.Equal(VideoEnhanceRoute.OnDeviceSgsr, d.RenderedSrRoute);
            VideoEnhanceRules.ApplyRenderedStatus(d, -1, false, 90);
            Assert.Equal(VideoEnhanceRoute.Off, d.RenderedSrRoute);
            d.IsPico3D = true;
            VideoEnhanceRules.ApplyRenderedStatus(d, 2, false, 90);
            Assert.Equal(VideoEnhanceRoute.Off, d.RenderedSrRoute);
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(2560, 1440, 72)]
        public void PcHandoffKeepsOriginalFormatOnlyForTheSamePartAndSession(int w, int h, int fps)
        {
            var input = new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                Pc = new PcEnhanceCapabilities { Available = true, SupportsSr = true, SupportsVfi = true },
                IsPcLocalSource = true, VfiPreference = VideoFrameInterpMode.PcAi,
                SourceWidth = 1280, SourceHeight = 720, SourceFps = 24
            };
            var before = VideoEnhanceRules.Evaluate(input);
            Assert.True(before.WantPcEnhanceSession);
            var saved = new PcEnhanceSource("movie", "play1", "avm:1:101", input);
            Assert.True(saved.Matches("movie", "play1", "avm:1:101"));
            Assert.False(saved.Matches("movie", "play1", "avm:1:202"));
            Assert.False(saved.Matches("movie", "play2", "avm:1:101"));
            input.SourceWidth = w;
            input.SourceHeight = h;
            input.SourceFps = fps;
            Assert.False(VideoEnhanceRules.Evaluate(input).WantPcEnhanceSession);
            saved.ApplyFormat(input);
            Assert.True(before.Matches(VideoEnhanceRules.Evaluate(input)));
            input.AllowPcAutoEnhance = false;
            Assert.False(VideoEnhanceRules.Evaluate(input).WantPcEnhanceSession);
        }

        [Fact]
        public void AvmEnhancementUsesResolvedPartBeforeCatalogFile()
        {
            Assert.Equal(202, VideoEnhanceRules.AvmSourceFile(202, 101, 101));
            Assert.Equal(202, VideoEnhanceRules.AvmSourceFile(0, 202, 101));
            Assert.Equal(101, VideoEnhanceRules.AvmSourceFile(0, 0, 101));
        }

        [Fact]
        public void DetectPlatform_RecognizesQuest3_Quest2_AndPicoSpacePro()
        {
            Assert.Equal(HeadsetPlatformId.Quest3, VideoEnhancePlatformProfile.DetectPlatform("Oculus Quest 3", "Snapdragon XR2 Gen 2", "Adreno (TM) 740"));
            Assert.Equal(HeadsetPlatformId.Quest3S, VideoEnhancePlatformProfile.DetectPlatform("Meta Quest 3S", "Snapdragon XR2 Gen 2", "Adreno 740"));
            Assert.Equal(HeadsetPlatformId.Quest2, VideoEnhancePlatformProfile.DetectPlatform("Oculus Quest 2", "Snapdragon XR2", "Adreno 650"));
            Assert.Equal(HeadsetPlatformId.PicoSpacePro, VideoEnhancePlatformProfile.DetectPlatform("PICO Space Pro", "Snapdragon XR2+ Gen 2", "Adreno 740"));
            Assert.Equal(HeadsetPlatformId.PicoSpacePro, VideoEnhancePlatformProfile.DetectPlatform("PICO B3110", "", "Adreno (TM) 840"));
        }

        [Fact]
        public void Pico4ModelsTakePrecedenceOverChipsetHints()
        {
            foreach (string model in new[] { "PICO 4", "Pico PICO_4", "PICO A8110", "PICOA8110", "A8110" })
                Assert.Equal(HeadsetPlatformId.Pico4, VideoEnhancePlatformProfile.DetectPlatform(model, "kona", "Adreno 650"));
            foreach (string model in new[] { "PICO-4-Ultra", "Pico PICO 4 Ultra", "PICO 4U", "A9210", "Pico A9210" })
                Assert.Equal(HeadsetPlatformId.Pico4Ultra, VideoEnhancePlatformProfile.DetectPlatform(model, "XR2 Gen 2", "Adreno 740"));
            Assert.Equal(HeadsetPlatformId.Pico4, VideoEnhancePlatformProfile.DetectPico("", "phoenix"));
            Assert.Equal(HeadsetPlatformId.Pico4Ultra, VideoEnhancePlatformProfile.DetectPico("unknown", "sparrow"));
            Assert.Equal(HeadsetPlatformId.PicoSpacePro, VideoEnhancePlatformProfile.DetectPico("B3110", "swan"));
            Assert.Equal(HeadsetPlatformId.Unknown, VideoEnhancePlatformProfile.DetectPico("swan_x86_64", "pico_spaceos_emulator_x86_64"));
            Assert.Equal(HeadsetPlatformId.Unknown, VideoEnhancePlatformProfile.DetectPico("swan_x86_64", "swan"));
            Assert.Equal(HeadsetPlatformId.Unknown, VideoEnhancePlatformProfile.DetectPico("PICO 4 Pro", "phoenix"));
            Assert.Equal(HeadsetPlatformId.Unknown, VideoEnhancePlatformProfile.DetectPlatform("Pico Other Ultra", "XR2 Gen 2"));
        }

        [Theory]
        [InlineData(HeadsetPlatformId.Pico4, false)]
        [InlineData(HeadsetPlatformId.Pico4Ultra, true)]
        public void Pico4LimitsEnhancementWithoutDisablingPlaybackOrPc(HeadsetPlatformId id, bool ultra)
        {
            var p = VideoEnhancePlatformProfile.ForPlatform(id);
            Assert.True(p.IsPico && p.SupportsSharedMono);
            Assert.False(p.AllowCinemaRefreshMatch);
            Assert.False(RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
                { Platform = id, IsPicoRuntime = true, HasVideoFrame = true, SourceWidth = 1920, SourceHeight = 1080 }).Allowed);
            var input = new VideoEnhanceEvalInput {
                Platform = p, SourceWidth = 1280, SourceHeight = 720, SourceFps = 24f,
                CurrentDisplayHz = 90f, SrPreference = VideoSuperResMode.Anime
            };
            var d = VideoEnhanceRules.Evaluate(input);
            Assert.Equal(ultra ? OnDeviceSrShaderMode.AnimeLumaCnn : OnDeviceSrShaderMode.SgsrV1, d.OnDeviceSrMode);
            input.VfiPreference = VideoFrameInterpMode.OnDevice;
            Assert.Equal(ultra ? OnDeviceVfiMode.FullRefresh : OnDeviceVfiMode.Off, VideoEnhanceRules.Evaluate(input).OnDeviceVfi);
            input.IsOnDevice3DActive = true;
            d = VideoEnhanceRules.Evaluate(input);
            Assert.True(d.IsPico3D && d.OnDeviceVfiBlocked);
            Assert.Equal(OnDeviceVfiMode.Off, d.OnDeviceVfi);
            Assert.Equal(OnDeviceSrShaderMode.Off, d.OnDeviceSrMode);
            input.IsOnDevice3DActive = false;
            input.UsesColorKey = true;
            Assert.Equal(OnDeviceVfiMode.Off, VideoEnhanceRules.Evaluate(input).OnDeviceVfi);
            input.UsesColorKey = false;
            input.Pc = new PcEnhanceCapabilities { Available = true, SupportsVfi = true };
            input.IsPcLocalSource = input.AllowPcAutoEnhance = true;
            input.VfiPreference = VideoFrameInterpMode.PcAi;
            Assert.Equal(VideoVfiRoute.PcRealtime, VideoEnhanceRules.Evaluate(input).VfiRoute);
        }

        [Fact]
        public void DecouplingHook1_PlatformProfilesSeparateQuestAndPicoLimits()
        {
            var q3 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3);
            var q2 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest2);
            var pico = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro);

            Assert.True(q3.AllowSgsr);
            Assert.True(q3.AllowAnimeLumaCnn);
            Assert.Equal(1080, q3.SrMaxSourceHeight);
            Assert.False(q3.SupportsSharedMono);

            Assert.True(q2.AllowSgsr);
            Assert.False(q2.AllowAnimeLumaCnn);
            Assert.False(q2.AllowCinemaRefreshMatch);

            Assert.True(pico.SupportsSharedMono);
            Assert.True(pico.NominalOverlayEyeWidth >= 3840);
            Assert.True(pico.PreferredPcTargetHeight > q3.PreferredPcTargetHeight);
        }

        [Fact]
        public void OnDeviceSr_FullStrengthBelow900p_LightClarityAt1080p_AndBypasses1440pOnQuest3()
        {
            var q3 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3);

            var d720 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 1280,
                SourceHeight = 720,
                SourceFps = 30f,
                OutputEyeWidth = 2560,
                OutputEyeHeight = 2160
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceSgsr, d720.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.SgsrV1, d720.OnDeviceSrMode);

            var d1080 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 30f,
                OutputEyeWidth = 2560,
                OutputEyeHeight = 2160
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceSgsr, d1080.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.SgsrV1, d1080.OnDeviceSrMode);
            Assert.True(d1080.OnDeviceSrStrength < d720.OnDeviceSrStrength);

            var d1440 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 2560,
                SourceHeight = 1440,
                SourceFps = 30f,
                OutputEyeWidth = 2560,
                OutputEyeHeight = 2160
            });
            Assert.Equal(VideoEnhanceRoute.Off, d1440.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.Off, d1440.OnDeviceSrMode);
        }

        [Fact]
        public void AnimeMode_SelectsPlatformAnime4kTier_StepsDownHighFpsAndWatchdog_AndDegradesToSgsr()
        {
            var q3 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3);
            var pico = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro);
            var q2 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest2);

            Assert.Equal(Anime4kTier.Small, q3.PreferredAnime4kTier);
            Assert.Equal(Anime4kTier.Medium, pico.PreferredAnime4kTier);
            Assert.Equal(Anime4kTier.Off, q2.PreferredAnime4kTier);

            var q3Normal = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Anime,
                SourceWidth = 1280,
                SourceHeight = 720,
                SourceFps = 24f,
                OutputEyeWidth = 2560,
                OutputEyeHeight = 2160
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceAnimeCnn, q3Normal.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.AnimeLumaCnn, q3Normal.OnDeviceSrMode);
            Assert.Equal(Anime4kTier.Small, q3Normal.OnDeviceAnimeTier);
            Assert.Equal("端侧 Anime4K (S)", q3Normal.ActiveBadge);

            var pico24 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Anime,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceAnimeCnn, pico24.SrRoute);
            Assert.Equal(Anime4kTier.Medium, pico24.OnDeviceAnimeTier);
            Assert.Equal("端侧 Anime4K (M)", pico24.ActiveBadge);

            var pico1080p60 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Anime,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 60f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceAnimeCnn, pico1080p60.SrRoute);
            Assert.Equal(Anime4kTier.Small, pico1080p60.OnDeviceAnimeTier);

            var picoStep1 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Anime,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160,
                AnimeTierDowngraded = true
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceAnimeCnn, picoStep1.SrRoute);
            Assert.Equal(Anime4kTier.Small, picoStep1.OnDeviceAnimeTier);
            Assert.False(pico24.Matches(picoStep1));

            var picoStep2 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Anime,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160,
                AnimeTierDowngraded = true,
                AnimeOverloaded = true
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceSgsr, picoStep2.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.SgsrV1, picoStep2.OnDeviceSrMode);
            Assert.Equal(Anime4kTier.Off, picoStep2.OnDeviceAnimeTier);

            var picoStep3 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Anime,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160,
                SustainedFrameDrops = true
            });
            Assert.Equal(VideoEnhanceRoute.Off, picoStep3.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.Off, picoStep3.OnDeviceSrMode);
        }

        [Fact]
        public void AnimeMode_UsesLumaRestoreUpTo1080p_AndDegradesToSgsrUnderThermalOr3D()
        {
            var q3 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3);

            var normal = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Anime,
                SourceWidth = 1280,
                SourceHeight = 720,
                SourceFps = 24f,
                OutputEyeWidth = 2560,
                OutputEyeHeight = 2160
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceAnimeCnn, normal.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.AnimeLumaCnn, normal.OnDeviceSrMode);

            var hot = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Anime,
                SourceWidth = 1280,
                SourceHeight = 720,
                SourceFps = 24f,
                ThermalThrottled = true
            });
            Assert.Equal(VideoEnhanceRoute.OnDeviceSgsr, hot.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.SgsrV1, hot.OnDeviceSrMode);
        }

        [Fact]
        public void FrameInterp_StrictlyPcOnly_DisabledForOnline_DeviceLocal_3D_60fps_AndOfflinePc()
        {
            var q3 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3);
            var pcOk = new PcEnhanceCapabilities
            {
                Available = true,
                GpuTier = "high",
                MaxTargetHeight = 1440,
                MaxTargetFps = 90f,
                SupportsSr = true,
                SupportsVfi = true
            };

            var online = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                Pc = pcOk,
                VfiPreference = VideoFrameInterpMode.PcAi,
                AllowPcAutoEnhance = true,
                IsPcLocalSource = false,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 30f
            });
            Assert.Equal(VideoVfiRoute.Off, online.VfiRoute);
            Assert.False(online.WantPcEnhanceSession);

            var with3d = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                Pc = pcOk,
                VfiPreference = VideoFrameInterpMode.PcAi,
                AllowPcAutoEnhance = true,
                IsPcLocalSource = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 30f,
                IsOnDevice3DActive = true
            });
            Assert.Equal(VideoVfiRoute.Off, with3d.VfiRoute);

            var fps60 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                Pc = pcOk,
                VfiPreference = VideoFrameInterpMode.PcAi,
                AllowPcAutoEnhance = true,
                IsPcLocalSource = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 60f
            });
            Assert.Equal(VideoVfiRoute.Off, fps60.VfiRoute);

            var offline = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                Pc = PcEnhanceCapabilities.Unavailable("PC 服务未连接"),
                VfiPreference = VideoFrameInterpMode.PcAi,
                AllowPcAutoEnhance = true,
                IsPcLocalSource = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 30f
            });
            Assert.Equal(VideoVfiRoute.Off, offline.VfiRoute);
            Assert.False(offline.WantPcEnhanceSession);
        }

        [Fact]
        public void DecouplingHook3_PcTargetsFollowHeadsetProfileAndPcCaps_NeverHardcoded()
        {
            var pcUltra = new PcEnhanceCapabilities
            {
                Available = true,
                GpuTier = "ultra",
                MaxTargetHeight = 2160,
                MaxTargetFps = 120f,
                SupportsSr = true,
                SupportsVfi = true
            };

            var q3Decision = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3),
                Pc = pcUltra,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.PcAi,
                AllowPcAutoEnhance = true,
                IsPcLocalSource = true,
                SourceWidth = 1280,
                SourceHeight = 720,
                SourceFps = 30f
            });
            Assert.True(q3Decision.WantPcEnhanceSession);
            Assert.Equal(1440, q3Decision.PcRequestTargetHeight);
            Assert.Equal(90f, q3Decision.PcRequestTargetFps);

            var picoDecision = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                Pc = pcUltra,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.PcAi,
                AllowPcAutoEnhance = true,
                IsPcLocalSource = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 30f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160
            });
            Assert.True(picoDecision.WantPcEnhanceSession);
            Assert.Equal(2160, picoDecision.PcRequestTargetHeight);
            Assert.Equal(90f, picoDecision.PcRequestTargetFps);

            // Online sources (Bilibili/Emby) must NEVER relay through PC; SR runs on-device while VFI stays Off
            var bili = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3),
                Pc = pcUltra,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.PcAi,
                AllowPcAutoEnhance = true,
                IsPcLocalSource = false,
                SourceWidth = 1280,
                SourceHeight = 720,
                SourceFps = 30f
            });
            Assert.False(bili.WantPcEnhanceSession);
            Assert.Equal(VideoEnhanceRoute.OnDeviceSgsr, bili.SrRoute);
            Assert.Equal(VideoVfiRoute.Off, bili.VfiRoute);
        }

        [Fact]
        public void CinemaRefreshMatch_Prefers96HzOver72HzFor24fpsLongForm_IncludingVirtualEnvironments()
        {
            var q3 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3);

            var d96 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.Off,
                CinemaRefreshMatchEnabled = true,
                InHeavyVirtualEnvironment = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 23.976f,
                DurationSeconds = 190.19,
                AvailableDisplayHz = new[] { 72f, 80f, 90f, 96f, 120f }
            });
            Assert.Equal(96f, d96.RecommendedDisplayHz);

            var d72 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Off,
                VfiPreference = VideoFrameInterpMode.Off,
                CinemaRefreshMatchEnabled = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                DurationSeconds = 5400,
                AvailableDisplayHz = new[] { 72f, 80f, 90f, 120f }
            });
            Assert.Equal(72f, d72.RecommendedDisplayHz);

            var shortClip = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Off,
                VfiPreference = VideoFrameInterpMode.Off,
                CinemaRefreshMatchEnabled = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                DurationSeconds = 45,
                AvailableDisplayHz = new[] { 72f, 90f, 96f }
            });
            Assert.Equal(0f, shortClip.RecommendedDisplayHz);
        }

        [Fact]
        public void DeviceLocalFolders_NeverRouteToPcEnhance()
        {
            Assert.False(VideoEnhanceRules.IsPcLocalMediaSource("device_local", "content://media/external/video/media/42"));
            Assert.False(VideoEnhanceRules.IsPcLocalMediaSource("local", "content://com.android.externalstorage.documents/document/primary%3AMovies%2Fclip.mp4"));
            Assert.False(VideoEnhanceRules.IsPcLocalMediaSource("local", "/storage/emulated/0/Movies/demo.mp4"));
            Assert.False(VideoEnhanceRules.IsPcLocalMediaSource("local", "device-ext:uri:content://foo/bar"));
            Assert.True(VideoEnhanceRules.IsPcLocalMediaSource("local", "avm:12:3"));
            Assert.True(VideoEnhanceRules.IsPcLocalMediaSource("avm", "http://paired.test:8770/api/files/12"));
        }

        [Fact]
        public void SustainedFrameDrops_DisablesOnDeviceSr_UntilCooldownExpires()
        {
            var pico = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro);
            var dropped = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 60f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160,
                SustainedFrameDrops = true
            });
            Assert.Equal(VideoEnhanceRoute.Off, dropped.SrRoute);
            Assert.Equal(OnDeviceSrShaderMode.Off, dropped.OnDeviceSrMode);
        }

        [Fact]
        public void BilibiliMediaUrlRules_AllowsEdgeMirrors_PrioritizesFastCdnOverPcdn_AndBlocksSsrf()
        {
            var ordered = BilibiliMediaUrlRules.FilterAndOrderMediaUrls(new[]
            {
                "https://xy122x224x33x93xy.mcdn.bilivideo.cn:8082/upgcxcode/a.m4s",
                "https://xy116x196x140x17xy.edge.mountaintoys.cn:8082/upgcxcode/a.m4s",
                "https://b-baaac34qq3xtu6cut7jmqpb0kzc.edge.mountaintoys.cn:4483/upgcxcode/a.m4s",
                "https://upos-sz-mirrorcoso1.bilivideo.com/upgcxcode/a.m4s",
                "http://127.0.0.1:8080/secret.m4s",
                "https://198.51.100.5/internal.m4s",
                "https://router.local/a.m4s",
                "https://untrusted.invalid/media/a.m3u8",
                "http://unknown-third-party.example.com/a.m4s",
                "https://user:pass@b-baaac34qq3xtu6cut7jmqpb0kzc.edge.mountaintoys.cn:4483/a.m4s"
            });

            Assert.Equal(4, ordered.Count);
            Assert.Contains("upos-sz-mirrorcoso1.bilivideo.com", ordered[0]);
            Assert.Contains("b-baaac34qq3xtu6cut7jmqpb0kzc.edge.mountaintoys.cn", ordered[1]);
            Assert.Contains("xy122x224x33x93xy.mcdn.bilivideo.cn", ordered[2]);
            Assert.Contains("xy116x196x140x17xy.edge.mountaintoys.cn", ordered[3]);

            // Real-world case where Bilibili returns only mcdn + edge.mountaintoys.cn: keep >=2 mirrors so BilibiliMirror stays active.
            var mcdnPlusEdge = BilibiliMediaUrlRules.FilterAndOrderMediaUrls(new[]
            {
                "https://xy122x224x10x217xy.mcdn.bilivideo.cn:8082/a.m4s",
                "https://b-baa60aqem3bh13brw4cu3zj6kob711a.edge.mountaintoys.cn:4483/a.m4s",
                "https://b-baaac34qq3xtu6cut7jmqpb0kzc.edge.mountaintoys.cn:4483/a.m4s"
            });
            Assert.Equal(3, mcdnPlusEdge.Count);
            Assert.Contains("b-baa60aqem3bh13brw4cu3zj6kob711a.edge.mountaintoys.cn", mcdnPlusEdge[0]);
            Assert.Contains("b-baaac34qq3xtu6cut7jmqpb0kzc.edge.mountaintoys.cn", mcdnPlusEdge[1]);
            Assert.Contains("xy122x224x10x217xy.mcdn.bilivideo.cn", mcdnPlusEdge[2]);
        }

        [Fact]
        public void VideoEnhanceDecision_Matches_DetectsFieldChangesOnly()
        {
            var pico = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro);
            var a = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 3840,
                SourceHeight = 2160,
                SourceFps = 30f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160
            });
            var b = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 3840,
                SourceHeight = 2160,
                SourceFps = 30f,
                OutputEyeWidth = 3840,
                OutputEyeHeight = 2160
            });
            Assert.True(a.Matches(b));
            Assert.False(a.Matches(null));

            b.ActiveBadge = "SGSR v1";
            Assert.False(a.Matches(b));
        }

        [Fact]
        public void PicoOnlyDownshiftsForSettledMonoOrImmediateProtection()
        {
            var budget = new PicoPlaybackBudget();
            Assert.True(budget.HoldRefresh(true, 0, true)); // last mono-looking frame before handoff
            Assert.True(budget.HoldRefresh(false, .014));
            Assert.True(budget.HoldRefresh(true, .41, true));
            Assert.True(budget.HoldRefresh(true, .843, true));
            Assert.True(budget.HoldRefresh(true, 1, true, changingMode: true));
            Assert.False(budget.HoldRefresh(true, 1.1)); // 3D restored
            Assert.True(budget.HoldRefresh(true, 2, true));
            Assert.False(budget.HoldRefresh(true, 2.5, true)); // continuing 2D
            Assert.False(budget.HoldRefresh(true, 3));
            Assert.True(budget.HoldRefresh(true, 4, true));
            Assert.False(budget.HoldRefresh(true, 4.01, electiveMono72: false)); // forced step-down
        }

        [Fact]
        public void PicoGapAndThermalRecoveryHaveHysteresis()
        {
            var budget = new PicoPlaybackBudget();
            Assert.False(budget.HoldRefresh(true, 0));
            Assert.True(budget.HoldRefresh(false, 1));
            Assert.True(budget.HoldRefresh(false, 2.3));
            Assert.False(budget.HoldRefresh(true, 2.5));
            Assert.True(budget.HoldRefresh(false, 3));
            Assert.False(budget.HoldRefresh(false, 5.5));
            Assert.False(budget.HoldRefresh(false, 9));
            budget.ObserveThermal(2);
            Assert.False(budget.ThermalProtection);
            budget.ObserveThermal(3);
            budget.ObserveThermal(2);
            Assert.True(budget.ThermalProtection);
            budget.ObserveThermal(1);
            Assert.False(budget.ThermalProtection);
        }

        [Fact]
        public void PicoColorKeyAndSevereHeatKeepSourceFramesAndRespectPcSelection()
        {
            var input = new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                SourceWidth = 1920, SourceHeight = 1080, SourceFps = 30f, UsesColorKey = true,
                VfiPreference = VideoFrameInterpMode.OnDevice, SrPreference = VideoSuperResMode.Auto
            };
            var keyed = VideoEnhanceRules.Evaluate(input);
            Assert.Equal(OnDeviceVfiMode.Off, keyed.OnDeviceVfi);
            Assert.Equal(OnDeviceSrShaderMode.Off, keyed.OnDeviceSrMode);
            Assert.Contains("抠像", keyed.StatusReason);
            input.UsesColorKey = false;
            var normal = VideoEnhanceRules.Evaluate(input);
            Assert.Equal(OnDeviceVfiMode.FullRefresh, normal.OnDeviceVfi);
            Assert.Equal(OnDeviceSrShaderMode.SgsrV1, normal.OnDeviceSrMode);
            input.ThermalProtection = true;
            var hot = VideoEnhanceRules.Evaluate(input);
            Assert.Equal(OnDeviceVfiMode.Off, hot.OnDeviceVfi);
            Assert.Equal(OnDeviceSrShaderMode.Off, hot.OnDeviceSrMode);
            input.UsesColorKey = true;
            input.AllowPcAutoEnhance = input.IsPcLocalSource = true;
            input.Pc = new PcEnhanceCapabilities { Available = true, SupportsSr = true };
            input.VfiPreference = VideoFrameInterpMode.Off;
            var pc = VideoEnhanceRules.Evaluate(input);
            Assert.True(pc.WantPcEnhanceSession);
            Assert.Equal(OnDeviceSrShaderMode.Off, pc.OnDeviceSrMode);
        }

        [Fact]
        public void PicoOverloadKeepsSrAndNeverSwitchesTo72Hz()
        {
            var input = new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                SourceWidth = 1920, SourceHeight = 1080, SourceFps = 24f, CurrentDisplayHz = 90,
                AvailableDisplayHz = new[] { 72f, 90f },
                VfiPreference = VideoFrameInterpMode.OnDevice, SrPreference = VideoSuperResMode.Auto
            };
            var full = VideoEnhanceRules.Evaluate(input);
            Assert.Equal(OnDeviceVfiMode.FullRefresh, full.OnDeviceVfi);
            Assert.Equal(90f, full.RecommendedDisplayHz);
            input.NativeVfiStepDown = PicoPlaybackBudget.StepAfterDrops(full.OnDeviceVfi);
            var reduced = VideoEnhanceRules.Evaluate(input);
            Assert.Equal(OnDeviceVfiMode.Off, reduced.OnDeviceVfi);
            Assert.Equal(OnDeviceSrShaderMode.SgsrV1, reduced.OnDeviceSrMode);
            Assert.Equal(0f, reduced.RecommendedDisplayHz);

            // Unknown FPS (e.g. Bilibili DASH -1.0 before PTS estimation) must not start VFI or switch refresh rate.
            var unknownFps = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                SourceWidth = 3840, SourceHeight = 2160, SourceFps = 0f, CurrentDisplayHz = 90,
                AvailableDisplayHz = new[] { 72f, 90f },
                VfiPreference = VideoFrameInterpMode.OnDevice
            });
            Assert.Equal(VideoVfiRoute.Off, unknownFps.VfiRoute);
            Assert.Equal(OnDeviceVfiMode.Off, unknownFps.OnDeviceVfi);
            Assert.Equal(0f, unknownFps.RecommendedDisplayHz);

            // 60fps 4K must stay native at 90Hz with zero VFI or refresh rate switch.
            var fps60 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro),
                SourceWidth = 3840, SourceHeight = 2160, SourceFps = 59.94f, CurrentDisplayHz = 90,
                AvailableDisplayHz = new[] { 72f, 90f },
                VfiPreference = VideoFrameInterpMode.OnDevice
            });
            Assert.Equal(VideoVfiRoute.Off, fps60.VfiRoute);
            Assert.Equal(0f, fps60.RecommendedDisplayHz);
        }

        [Fact]
        public void OnDeviceVfi_Locks1To1WithDisplayVsync_SwitchesTo96Or100Or72Hz_AndRestoresOnExit()
        {
            var pico = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.PicoSpacePro);
            var q3 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3);
            var q2 = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest2);

            var q3Cinema24 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 23.976f,
                CurrentDisplayHz = 90f,
                AvailableDisplayHz = new[] { 72f, 80f, 90f, 96f, 100f, 120f }
            });
            Assert.Equal(VideoVfiRoute.OnDeviceFull, q3Cinema24.VfiRoute);
            Assert.Equal(OnDeviceVfiMode.FullRefresh, q3Cinema24.OnDeviceVfi);
            Assert.Equal(96f, q3Cinema24.RecommendedDisplayHz);
            Assert.Contains("端侧 96帧", q3Cinema24.ActiveBadge);

            var q3Pal25 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Off,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 25f,
                CurrentDisplayHz = 90f,
                AvailableDisplayHz = new[] { 72f, 80f, 90f, 96f, 100f, 120f }
            });
            Assert.Equal(100f, q3Pal25.RecommendedDisplayHz);
            Assert.Equal("端侧 100帧", q3Pal25.ActiveBadge);

            var v4k = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 3840,
                SourceHeight = 2160,
                SourceFps = 23.976f,
                CurrentDisplayHz = 90f,
                CinemaRefreshMatchEnabled = true,
                DurationSeconds = 3600,
                AvailableDisplayHz = new[] { 72f, 90f }
            });
            Assert.Equal(VideoVfiRoute.OnDeviceFull, v4k.VfiRoute);
            Assert.Equal(OnDeviceVfiMode.FullRefresh, v4k.OnDeviceVfi);
            Assert.False(v4k.WantPcEnhanceSession);
            Assert.Equal(90f, v4k.RecommendedDisplayHz);

            var picoCinema24Off = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                VfiPreference = VideoFrameInterpMode.Off,
                SourceWidth = 3840,
                SourceHeight = 2160,
                SourceFps = 23.976f,
                CurrentDisplayHz = 90f,
                CinemaRefreshMatchEnabled = true,
                DurationSeconds = 3600,
                AvailableDisplayHz = new[] { 72f, 90f }
            });
            Assert.Equal(0f, picoCinema24Off.RecommendedDisplayHz);

            var v3d1080 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                IsOnDevice3DActive = true,
                AvailableDisplayHz = new[] { 72f, 90f }
            });
            Assert.Equal(VideoVfiRoute.OnDeviceFull, v3d1080.VfiRoute);
            Assert.Equal(OnDeviceVfiMode.FullRefresh, v3d1080.OnDeviceVfi);

            var v3d4k = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 3840,
                SourceHeight = 2160,
                SourceFps = 24f,
                IsOnDevice3DActive = true
            });
            Assert.Equal(VideoVfiRoute.Off, v3d4k.VfiRoute);

            var q3OnDevice3d = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                IsOnDevice3DActive = true,
                AvailableDisplayHz = new[] { 72f, 80f, 90f, 96f, 120f }
            });
            Assert.Equal(VideoVfiRoute.Off, q3OnDevice3d.VfiRoute);
            Assert.Equal(OnDeviceVfiMode.Off, q3OnDevice3d.OnDeviceVfi);
            Assert.Contains("自动暂停端侧补帧", q3OnDevice3d.StatusReason);

            var q3OnDevice3dExited = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Auto,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                IsOnDevice3DActive = false,
                AvailableDisplayHz = new[] { 72f, 80f, 90f, 96f, 120f }
            });
            Assert.Equal(VideoVfiRoute.OnDeviceFull, q3OnDevice3dExited.VfiRoute);
            Assert.Equal(OnDeviceVfiMode.FullRefresh, q3OnDevice3dExited.OnDeviceVfi);

            var q3NativeStereo = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                SrPreference = VideoSuperResMode.Off,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 3840,
                SourceHeight = 1080,
                SourceFps = 24f,
                IsNativeStereo = true,
                IsOnDevice3DActive = false,
                AvailableDisplayHz = new[] { 72f, 80f, 90f, 96f, 120f }
            });
            Assert.Equal(VideoVfiRoute.OnDeviceFull, q3NativeStereo.VfiRoute);
            Assert.Equal(OnDeviceVfiMode.FullRefresh, q3NativeStereo.OnDeviceVfi);

            var step1 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                SrPreference = VideoSuperResMode.Off,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                NativeVfiStepDown = 1,
                CurrentDisplayHz = 90f,
                AvailableDisplayHz = new[] { 72f, 90f }
            });
            Assert.Equal(VideoVfiRoute.Off, step1.VfiRoute);
            Assert.Equal(OnDeviceVfiMode.Off, step1.OnDeviceVfi);
            Assert.Equal(0f, step1.RecommendedDisplayHz);

            var q2Steady = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q2,
                SrPreference = VideoSuperResMode.Off,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                AvailableDisplayHz = new[] { 72f, 80f, 90f, 120f }
            });
            Assert.Equal(VideoVfiRoute.OnDevice72, q2Steady.VfiRoute);
            Assert.Equal(72f, q2Steady.RecommendedDisplayHz);

            var no72Fallback = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                NativeVfiStepDown = 1,
                AvailableDisplayHz = new[] { 90f }
            });
            Assert.Equal(VideoVfiRoute.Off, no72Fallback.VfiRoute);
            Assert.Equal(0f, no72Fallback.RecommendedDisplayHz);

            var step2 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = pico,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 24f,
                NativeVfiStepDown = 2
            });
            Assert.Equal(VideoVfiRoute.Off, step2.VfiRoute);

            var exited = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = q3,
                VfiPreference = VideoFrameInterpMode.OnDevice,
                SourceWidth = 0,
                SourceHeight = 0,
                SourceFps = 0f,
                CurrentDisplayHz = 72f,
                AvailableDisplayHz = new[] { 72f, 90f, 96f }
            });
            Assert.Equal(VideoVfiRoute.Off, exited.VfiRoute);
            Assert.Equal(0f, exited.RecommendedDisplayHz);
        }

        [Fact]
        public void NativeVfiUnavailable_DisablesVfiWithoutBlockingAnime4K()
        {
            foreach (var id in new[] { HeadsetPlatformId.Quest3, HeadsetPlatformId.PicoSpacePro })
            {
                var d = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
                {
                    Platform = VideoEnhancePlatformProfile.ForPlatform(id),
                    SrPreference = VideoSuperResMode.Anime,
                    VfiPreference = VideoFrameInterpMode.OnDevice,
                    SourceWidth = 1280,
                    SourceHeight = 720,
                    SourceFps = 24f,
                    OutputEyeWidth = 2560,
                    OutputEyeHeight = 2160,
                    NativeVfiUnavailable = true,
                    AvailableDisplayHz = new[] { 72f, 90f }
                });
                Assert.Equal(VideoVfiRoute.Off, d.VfiRoute);
                Assert.Equal(OnDeviceVfiMode.Off, d.OnDeviceVfi);
                Assert.Equal(VideoEnhanceRoute.OnDeviceAnimeCnn, d.SrRoute);
                Assert.Contains("零拷贝补帧不可用", d.StatusReason);
            }
        }
    }
}
