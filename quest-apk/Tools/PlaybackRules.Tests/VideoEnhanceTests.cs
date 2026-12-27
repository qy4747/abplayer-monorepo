using Xunit;
using ABPlayer;

namespace PlaybackRules.Tests
{
    public sealed class VideoEnhanceTests
    {
        [Fact]
        public void DetectPlatform_RecognizesQuest3_Quest2_AndPicoSpacePro()
        {
            Assert.Equal(HeadsetPlatformId.Quest3, VideoEnhancePlatformProfile.DetectPlatform("Oculus Quest 3", "Snapdragon XR2 Gen 2", "Adreno (TM) 740"));
            Assert.Equal(HeadsetPlatformId.Quest3S, VideoEnhancePlatformProfile.DetectPlatform("Meta Quest 3S", "Snapdragon XR2 Gen 2", "Adreno 740"));
            Assert.Equal(HeadsetPlatformId.Quest2, VideoEnhancePlatformProfile.DetectPlatform("Oculus Quest 2", "Snapdragon XR2", "Adreno 650"));
            Assert.Equal(HeadsetPlatformId.PicoSpacePro, VideoEnhancePlatformProfile.DetectPlatform("PICO Space Pro", "Snapdragon XR2+ Gen 2", "Adreno 740"));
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
        public void BuildStateSignature_IsStableForUnchangedDecision_AndChangesOnAnyVisibleMutation()
        {
            var d1 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3),
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 3840,
                SourceHeight = 2160,
                SourceFps = 30f,
                OutputEyeWidth = 2560,
                OutputEyeHeight = 2160
            });
            var d2 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3),
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 3840,
                SourceHeight = 2160,
                SourceFps = 30f,
                OutputEyeWidth = 2560,
                OutputEyeHeight = 2160
            });

            string sig1 = VideoEnhanceRules.BuildStateSignature(d1, false, VideoSuperResMode.Auto, VideoFrameInterpMode.Off, true, false);
            string sig2 = VideoEnhanceRules.BuildStateSignature(d2, false, VideoSuperResMode.Auto, VideoFrameInterpMode.Off, true, false);
            Assert.Equal(sig1, sig2);

            string sigCommitted = VideoEnhanceRules.BuildStateSignature(d1, true, VideoSuperResMode.Auto, VideoFrameInterpMode.Off, true, false);
            Assert.NotEqual(sig1, sigCommitted);

            string sigCinema = VideoEnhanceRules.BuildStateSignature(d1, false, VideoSuperResMode.Auto, VideoFrameInterpMode.Off, true, true);
            Assert.NotEqual(sig1, sigCinema);

            var d1080 = VideoEnhanceRules.Evaluate(new VideoEnhanceEvalInput
            {
                Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3),
                SrPreference = VideoSuperResMode.Auto,
                SourceWidth = 1920,
                SourceHeight = 1080,
                SourceFps = 30f,
                OutputEyeWidth = 2560,
                OutputEyeHeight = 2160
            });
            string sig1080 = VideoEnhanceRules.BuildStateSignature(d1080, false, VideoSuperResMode.Auto, VideoFrameInterpMode.Off, true, false);
            Assert.NotEqual(sig1, sig1080);
        }
    }
}
