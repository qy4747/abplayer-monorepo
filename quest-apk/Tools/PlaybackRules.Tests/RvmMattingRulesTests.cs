using System;
using Xunit;
using ABPlayer;

namespace PlaybackRules.Tests
{
    public class RvmMattingRulesTests
    {
        [Theory]
        [InlineData(RvmMattingState.Loading)]
        [InlineData(RvmMattingState.Verifying)]
        [InlineData(RvmMattingState.Active)]
        [InlineData(RvmMattingState.Degraded)]
        public void LateDv5RestoresChromaOnceBeforeFirstMask(RvmMattingState state)
        {
            var pending = new RvmPendingChroma { Mode = ChromaKeyMode.GreenScreen, Content = "a", Session = "1" };
            Assert.Equal(ChromaKeyMode.Off, pending.Resolve(state, "", false, "a", "1", ChromaKeyMode.Off));
            Assert.Equal(ChromaKeyMode.GreenScreen, pending.Resolve(RvmMattingState.Off, "dv5_unsupported", false, "a", "1", ChromaKeyMode.Off));
            Assert.Equal(ChromaKeyMode.Off, pending.Resolve(RvmMattingState.Error, "dv5_unsupported", false, "a", "1", ChromaKeyMode.Off));
        }

        [Theory]
        [InlineData(true, "a", "1", ChromaKeyMode.Off)]
        [InlineData(false, "b", "1", ChromaKeyMode.Off)]
        [InlineData(false, "a", "2", ChromaKeyMode.Off)]
        [InlineData(false, "a", "1", ChromaKeyMode.BlueScreen)]
        public void SuccessfulMaskOrChangedPlaybackCancelsChromaRestore(bool ready, string content, string session, ChromaKeyMode current)
        {
            var pending = new RvmPendingChroma { Mode = ChromaKeyMode.GreenScreen, Content = "a", Session = "1" };
            pending.Resolve(RvmMattingState.Active, "", ready, content, session, current);
            Assert.Equal(ChromaKeyMode.Off, pending.Resolve(RvmMattingState.Off, "dv5_unsupported", false, "a", "1", ChromaKeyMode.Off));
        }

        // ==================== Lifecycle State Machine ====================

        [Fact]
        public void Lifecycle_UncachedDownloadVerifyLoadActiveDegradeSmoothExit()
        {
            var sm = new RvmLifecycleStateMachine();
            Assert.Equal(RvmMattingState.Off, sm.State);
            Assert.False(sm.IsVisuallyActive);

            Assert.Equal(RvmMattingState.Downloading, sm.RequestEnable(modelAlreadyCached: false, RvmQualityTier.High));
            Assert.True(sm.IsBusyOrActive);
            Assert.False(sm.IsVisuallyActive);

            sm.OnDownloadProgress(0.45f);
            Assert.Equal(0.45f, sm.DownloadProgress, 4);
            Assert.Contains("45%", RvmMattingRules.StateLabel(sm.State, sm.ActiveTier, sm.DownloadProgress));

            Assert.Equal(RvmMattingState.Verifying, sm.OnDownloadCompleted());
            Assert.Equal(RvmMattingState.Loading, sm.OnModelVerified());
            Assert.Equal(RvmMattingState.Active, sm.OnEngineReady(RvmQualityTier.High));
            Assert.True(sm.IsVisuallyActive);

            // Step down to Balanced -> Degraded
            var stepDown = new RvmBudgetDecision
            {
                Action = RvmBudgetAction.StepDown,
                PreviousTier = RvmQualityTier.High,
                NextTier = RvmQualityTier.Balanced,
                Reason = "infer_budget_stepdown"
            };
            Assert.Equal(RvmMattingState.Degraded, sm.ApplyBudgetDecision(stepDown));
            Assert.Equal(RvmQualityTier.Balanced, sm.ActiveTier);
            Assert.True(sm.IsVisuallyActive);

            // Hard exit -> Exiting -> Off after fade completes
            var hardExit = new RvmBudgetDecision
            {
                Action = RvmBudgetAction.SmoothExit,
                PreviousTier = RvmQualityTier.Eco,
                NextTier = RvmQualityTier.Off,
                CircuitBroken = true,
                Reason = "thermal_critical"
            };
            Assert.Equal(RvmMattingState.Exiting, sm.ApplyBudgetDecision(hardExit));
            Assert.True(sm.IsVisuallyActive);
            Assert.Equal(RvmMattingState.Off, sm.OnSmoothExitFinished());
            Assert.False(sm.IsVisuallyActive);
        }

        [Fact]
        public void Lifecycle_CachedModelSkipsDownloadAndErrorCanRecover()
        {
            var sm = new RvmLifecycleStateMachine();
            Assert.Equal(RvmMattingState.Loading, sm.RequestEnable(modelAlreadyCached: true, RvmQualityTier.Balanced));
            Assert.Equal(1f, sm.DownloadProgress, 4);

            Assert.Equal(RvmMattingState.Error, sm.OnError("litert_compile_failed"));
            Assert.False(sm.IsBusyOrActive);
            Assert.Equal(RvmQualityTier.Off, sm.ActiveTier);

            Assert.Equal(RvmMattingState.Loading, sm.RequestEnable(modelAlreadyCached: true, RvmQualityTier.High));
            Assert.Equal(RvmMattingState.Active, sm.OnEngineReady(RvmQualityTier.High));

            // Immediate disable during Loading returns straight to Off
            sm.ResetToOff();
            sm.RequestEnable(modelAlreadyCached: true, RvmQualityTier.High);
            Assert.Equal(RvmMattingState.Loading, sm.State);
            Assert.Equal(RvmMattingState.Off, sm.RequestDisable(smoothExit: true, reason: "user_cancel"));

            // Immediate disable during Downloading also returns straight to Off
            sm.ResetToOff();
            sm.RequestEnable(modelAlreadyCached: false, RvmQualityTier.High);
            Assert.Equal(RvmMattingState.Downloading, sm.State);
            Assert.Equal(RvmMattingState.Off, sm.RequestDisable(smoothExit: true, reason: "user_cancel"));
        }

        // ==================== Eligibility & Platform / Projection Guardrails ====================

        [Fact]
        public void Eligibility_AllowsPicoAndQuest3Series_BlocksQuest2EmulatorVr360AndCriticalThermal()
        {
            var flatPico = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.PicoSpacePro,
                IsPicoRuntime = true,
                IsEmulator = false,
                ProjectionMode = 0,
                Vr180PopOutEnabled = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                HasVideoFrame = true,
                ThermalStatus = 0
            });
            Assert.True(flatPico.Allowed);
            Assert.False(flatPico.UsesPanoramaRoute);
            Assert.Equal(RvmQualityTier.High, flatPico.InitialTier);

            var vr180Pico = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.PicoSpacePro,
                IsPicoRuntime = true,
                ProjectionMode = 1,
                Vr180PopOutEnabled = true,
                SourceWidth = 3840,
                SourceHeight = 1920,
                HasVideoFrame = true,
                ThermalStatus = 2 // Moderate thermal caps initial tier at Balanced
            });
            Assert.True(vr180Pico.Allowed);
            Assert.True(vr180Pico.UsesPanoramaRoute);
            Assert.Equal(RvmQualityTier.Balanced, vr180Pico.InitialTier);

            // Quest 3 & Quest 3S allowed, capped at Balanced initial tier (never High)
            var quest3 = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.Quest3,
                IsPicoRuntime = false,
                ProjectionMode = 0,
                Vr180PopOutEnabled = true,
                HasVideoFrame = true,
                SourceWidth = 1920,
                SourceHeight = 1080,
                ThermalStatus = 0
            });
            Assert.True(quest3.Allowed);
            Assert.False(quest3.UsesPanoramaRoute);
            Assert.Equal(RvmQualityTier.Balanced, quest3.InitialTier);

            var quest3SVr180Warm = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.Quest3S,
                IsPicoRuntime = false,
                ProjectionMode = 1,
                Vr180PopOutEnabled = true,
                HasVideoFrame = true,
                SourceWidth = 3840,
                SourceHeight = 1920,
                ThermalStatus = 2 // Moderate thermal caps Quest 3/3S straight to Eco
            });
            Assert.True(quest3SVr180Warm.Allowed);
            Assert.True(quest3SVr180Warm.UsesPanoramaRoute);
            Assert.Equal(RvmQualityTier.Eco, quest3SVr180Warm.InitialTier);

            // Quest 3 blocked at Severe thermal (3)
            var quest3Severe = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.Quest3,
                IsPicoRuntime = false,
                ProjectionMode = 0,
                ThermalStatus = RvmMattingRules.Quest3ThermalExitLevel
            });
            Assert.False(quest3Severe.Allowed);

            // Quest 2 & Unknown blocked cleanly
            var quest2 = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.Quest2,
                IsPicoRuntime = false,
                ProjectionMode = 0,
                HasVideoFrame = true,
                SourceWidth = 1920,
                SourceHeight = 1080
            });
            Assert.False(quest2.Allowed);

            var unknown = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.Unknown,
                IsPicoRuntime = false,
                ProjectionMode = 0
            });
            Assert.False(unknown.Allowed);

            // VR360 blocked
            var vr360 = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.Quest3,
                IsPicoRuntime = false,
                ProjectionMode = 2,
                Vr180PopOutEnabled = true,
                HasVideoFrame = true,
                SourceWidth = 4096,
                SourceHeight = 2048
            });
            Assert.False(vr360.Allowed);

            // Emulator blocked
            var emu = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.Quest3,
                IsPicoRuntime = false,
                IsEmulator = true,
                ProjectionMode = 0
            });
            Assert.False(emu.Allowed);

            // Critical thermal blocked on PICO
            var hot = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.PicoSpacePro,
                IsPicoRuntime = true,
                ProjectionMode = 0,
                ThermalStatus = RvmMattingRules.ThermalCriticalExitLevel
            });
            Assert.False(hot.Allowed);
        }

        [Fact]
        public void Quest3DowngradeGuards_CapAtBalanced_ThermalSevereExits_NeverStepsUpToHigh()
        {
            Assert.Equal(RvmQualityTier.Balanced, RvmMattingRules.MaxAllowedTierForPlatform(HeadsetPlatformId.Quest3));
            Assert.Equal(RvmQualityTier.Balanced, RvmMattingRules.MaxAllowedTierForPlatform(HeadsetPlatformId.Quest3S));
            Assert.Equal(RvmQualityTier.Off, RvmMattingRules.MaxAllowedTierForPlatform(HeadsetPlatformId.Quest2));
            Assert.Equal(RvmQualityTier.High, RvmMattingRules.MaxAllowedTierForPlatform(HeadsetPlatformId.PicoSpacePro));

            // Quest 3 / 3S steady capture intervals, independent of asynchronous inference starts.
            Assert.Equal(60, RvmMattingRules.MinInferIntervalMsForPlatformAndTier(HeadsetPlatformId.Quest3, RvmQualityTier.Balanced));
            Assert.Equal(90, RvmMattingRules.MinInferIntervalMsForPlatformAndTier(HeadsetPlatformId.Quest3, RvmQualityTier.Eco));
            Assert.Equal(60, RvmMattingRules.MinInferIntervalMsForPlatformAndTier(HeadsetPlatformId.Quest3S, RvmQualityTier.Balanced));
            Assert.Equal(90, RvmMattingRules.MinInferIntervalMsForPlatformAndTier(HeadsetPlatformId.Quest3S, RvmQualityTier.Eco));
            Assert.Equal(0, RvmMattingRules.MinInferIntervalMsForPlatformAndTier(HeadsetPlatformId.PicoSpacePro, RvmQualityTier.High));

            // BudgetMonitor clamps start tier to Balanced on Quest 3 even if High was requested
            var mon = new RvmBudgetMonitor();
            mon.Reset(HeadsetPlatformId.Quest3, RvmQualityTier.High);
            Assert.Equal(RvmQualityTier.Balanced, mon.MaxAllowedTier);
            Assert.Equal(RvmQualityTier.Balanced, mon.CurrentTier);

            // Sustained ultra-healthy windows NEVER step Quest 3 up past Balanced to High
            var superHealthy = new RvmBudgetSampleWindow
            {
                AvgInferMs = 8.0f,
                VsyncOverrunRatio = 0.0f,
                ThermalStatus = 0,
                SampleCount = 30,
                WindowDurationSeconds = 10.0f
            };
            for (int i = 0; i < 6; i++)
            {
                var d = mon.EvaluateWindow(superHealthy);
                Assert.Equal(RvmBudgetAction.Hold, d.Action);
                Assert.Equal(RvmQualityTier.Balanced, d.NextTier);
            }

            // Thermal Moderate (2) immediately steps Quest 3 down Balanced -> Eco
            var dMod = mon.EvaluateWindow(new RvmBudgetSampleWindow
            {
                AvgInferMs = 15.0f,
                ThermalStatus = 2,
                SampleCount = 30
            });
            Assert.Equal(RvmBudgetAction.StepDown, dMod.Action);
            Assert.Equal(RvmQualityTier.Eco, dMod.NextTier);
            Assert.Equal(3, dMod.TargetCadenceDivisor);

            // After cooling + cooldown + 3 healthy windows, Quest 3 recovers Eco -> Balanced (never High)
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(superHealthy).Action);
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(superHealthy).Action);
            var dRec = mon.EvaluateWindow(superHealthy);
            Assert.Equal(RvmBudgetAction.StepUp, dRec.Action);
            Assert.Equal(RvmQualityTier.Balanced, dRec.NextTier);

            // Thermal Severe (3) immediately triggers smooth exit on Quest 3
            var dSev = mon.EvaluateWindow(new RvmBudgetSampleWindow
            {
                AvgInferMs = 12.0f,
                ThermalStatus = 3,
                SampleCount = 1
            });
            Assert.Equal(RvmBudgetAction.SmoothExit, dSev.Action);
            Assert.True(dSev.CircuitBroken);
            Assert.Equal("thermal_severe_exit", dSev.Reason);

            // Lifecycle reports Active (not Degraded) at Quest 3 nominal Balanced ceiling, Degraded at Eco
            var sm = new RvmLifecycleStateMachine();
            sm.RequestEnable(modelAlreadyCached: true, RvmQualityTier.Balanced, nominalTier: RvmQualityTier.Balanced);
            Assert.Equal(RvmMattingState.Active, sm.OnEngineReady(RvmQualityTier.Balanced));
            Assert.Equal(RvmMattingState.Degraded, sm.ApplyBudgetDecision(new RvmBudgetDecision
            {
                Action = RvmBudgetAction.StepDown,
                PreviousTier = RvmQualityTier.Balanced,
                NextTier = RvmQualityTier.Eco
            }));
        }

        [Theory]
        [InlineData(HeadsetPlatformId.Quest3)]
        [InlineData(HeadsetPlatformId.Quest3S)]
        public void QuestCpuMatting_AllowsMeasuredLoad_StillStepsDownAndExitsOnOverload(HeadsetPlatformId platform)
        {
            var mon = new RvmBudgetMonitor();
            mon.Reset(platform);
            var window = new RvmBudgetSampleWindow { SampleCount = 30, AvgInferMs = 33f };
            for (int i = 0; i < 3; i++)
                Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(window).Action);
            Assert.Equal(0, mon.ConsecutiveOverBudgetWindows);

            window.AvgInferMs = 43f;
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(window).Action);
            Assert.Equal(RvmQualityTier.Eco, mon.EvaluateWindow(window).NextTier);
            window.AvgInferMs = 58f;
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(window).Action);
            window.AvgInferMs = 59f;
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(window).Action);
            Assert.Equal("infer_budget_exit", mon.EvaluateWindow(window).Reason);

            mon.Reset(platform);
            window.ConsecutiveCatastrophicFrames = 3;
            Assert.Equal("catastrophic_infer_exit", mon.EvaluateWindow(window).Reason);
        }

        // ==================== Complete Bidirectional Mutual Exclusions ====================

        [Fact]
        public void MutualExclusion_BidirectionalMatrixWithChroma3DVfiRoomOcclusion()
        {
            // 1. Enabling RVM disables ChromaKey, aborts Mono2Stereo/ZipDepth 3D, pauses VFI, suppresses Room Occlusion & Window Passthrough.
            var enableRvm = RvmMattingRules.ResolveOnEnableRvm(new RvmActiveFeatures
            {
                ChromaMode = ChromaKeyMode.GreenScreen,
                OnDevice3DActiveOrRequested = true,
                PicoMono2StereoActive = true,
                ZipDepthActive = false,
                VfiActive = true,
                RoomForegroundOcclusionEnabled = true,
                WindowPassthroughVisible = true
            });
            Assert.True(enableRvm.DisableChromaKey);
            Assert.True(enableRvm.AbortOnDevice3D);
            Assert.True(enableRvm.PauseVfiAndEnhance);
            Assert.True(enableRvm.SuppressRoomOcclusion);
            Assert.True(enableRvm.SuppressWindowPassthrough);

            // 2. Reverse: Enabling ChromaKey disables RVM.
            var enableChroma = RvmMattingRules.ResolveOnEnableChromaKey(
                new RvmActiveFeatures { RvmActive = true },
                ChromaKeyMode.BlueScreen);
            Assert.True(enableChroma.DisableRvm);

            // Turning ChromaKey Off does NOT disable RVM.
            var disableChroma = RvmMattingRules.ResolveOnEnableChromaKey(
                new RvmActiveFeatures { RvmActive = true },
                ChromaKeyMode.Off);
            Assert.False(disableChroma.DisableRvm);

            // 3. Reverse: Enabling On-Device 3D disables RVM & ChromaKey.
            var enable3D = RvmMattingRules.ResolveOnEnableOnDevice3D(
                new RvmActiveFeatures { RvmActive = true, ChromaMode = ChromaKeyMode.Off });
            Assert.True(enable3D.DisableRvm);

            // 4. Reverse: Enabling Room Occlusion disables RVM.
            var enableOcclusion = RvmMattingRules.ResolveOnEnableRoomOcclusion(
                new RvmActiveFeatures { RvmActive = true });
            Assert.True(enableOcclusion.DisableRvm);
            Assert.False(RvmMattingRules.CanEnableRoomForegroundOcclusion(chromaActive: false, rvmActive: true));
            Assert.True(RvmMattingRules.CanEnableRoomForegroundOcclusion(chromaActive: false, rvmActive: false));

            // 5. On-Device 3D warmup abort by RVM never poisons depthFailed!
            Assert.False(RvmMattingRules.CanEnableOnDevice3D(ChromaKeyMode.Off, rvmActiveOrBusy: true));
            Assert.Equal(
                RvmWarmupCancelAction.CancelledByConflict,
                RvmMattingRules.EvaluateOnDevice3DWarmup(
                    isWarmupPending: true,
                    isOnDevice3DActive: false,
                    isOnDevice3DRequested: false,
                    chromaMode: ChromaKeyMode.Off,
                    rvmActiveOrBusy: true));
            Assert.Equal(
                RvmWarmupCancelAction.Failed,
                RvmMattingRules.EvaluateOnDevice3DWarmup(
                    isWarmupPending: true,
                    isOnDevice3DActive: false,
                    isOnDevice3DRequested: false,
                    chromaMode: ChromaKeyMode.Off,
                    rvmActiveOrBusy: false));
        }

        [Fact]
        public void MutualExclusion_VideoEnhanceRulesPausesVfiAndSrOnQuest3AndPicoWhileRvmActive_RestoresWhenOff()
        {
            foreach (var platformId in new[] { HeadsetPlatformId.Quest3, HeadsetPlatformId.PicoSpacePro })
            {
                var profile = VideoEnhancePlatformProfile.ForPlatform(platformId);
                var input = new VideoEnhanceEvalInput
                {
                    Platform = profile,
                    SrPreference = VideoSuperResMode.Auto,
                    VfiPreference = VideoFrameInterpMode.OnDevice,
                    SourceWidth = 1920,
                    SourceHeight = 1080,
                    SourceFps = 24f,
                    CurrentDisplayHz = 90f,
                    AvailableDisplayHz = new[] { 72f, 90f, 96f },
                    RvmMattingActive = true
                };

                var paused = VideoEnhanceRules.Evaluate(input);
                Assert.Equal(VideoVfiRoute.Off, paused.VfiRoute);
                Assert.Equal(OnDeviceVfiMode.Off, paused.OnDeviceVfi);
                Assert.Equal(VideoEnhanceRoute.Off, paused.SrRoute);
                Assert.Equal(OnDeviceSrShaderMode.Off, paused.OnDeviceSrMode);
                Assert.Contains("AI 人像抠像", paused.StatusReason);

                // Turning RVM off restores both VFI and SR without losing user preferences.
                input.RvmMattingActive = false;
                var restored = VideoEnhanceRules.Evaluate(input);
                Assert.NotEqual(VideoVfiRoute.Off, restored.VfiRoute);
                Assert.NotEqual(OnDeviceVfiMode.Off, restored.OnDeviceVfi);
                Assert.Equal(VideoEnhanceRoute.OnDeviceSgsr, restored.SrRoute);
            }
        }

        // ==================== Thermal & Per-Frame Budget Circuit Breaker ====================

        [Fact]
        public void BudgetMonitor_SteppedDownshiftToSmoothExitAndThermalCapHysteresis()
        {
            var mon = new RvmBudgetMonitor();
            mon.Reset(RvmQualityTier.High);

            // Typical B3110 on-device GPU inference (~14ms, 0% vsync overrun) stays smoothly in High tier (cadence 1).
            var healthyHigh = new RvmBudgetSampleWindow
            {
                AvgInferMs = 14.0f,
                MaxInferMs = 17.5f,
                InferOverBudgetRatio = 0.0f,
                VsyncOverrunRatio = 0.0f,
                ThermalStatus = 0,
                SampleCount = 30
            };
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(healthyHigh).Action);
            Assert.Equal(RvmQualityTier.High, mon.CurrentTier);

            var badHigh = new RvmBudgetSampleWindow
            {
                AvgInferMs = 25.0f, // > 22.0ms High budget
                MaxInferMs = 31.0f,
                InferOverBudgetRatio = 0.45f,
                VsyncOverrunRatio = 0.05f,
                ThermalStatus = 0,
                SampleCount = 30
            };

            // Window 1 over budget -> warning hold (no single-window jitter)
            var d1 = mon.EvaluateWindow(badHigh);
            Assert.Equal(RvmBudgetAction.Hold, d1.Action);
            Assert.Equal(RvmQualityTier.High, d1.NextTier);

            // Window 2 consecutive over budget -> step down High -> Balanced (cadence 2)
            var d2 = mon.EvaluateWindow(badHigh);
            Assert.Equal(RvmBudgetAction.StepDown, d2.Action);
            Assert.Equal(RvmQualityTier.Balanced, d2.NextTier);
            Assert.Equal(2, d2.TargetCadenceDivisor);

            // Two bad Balanced windows (> 28.0ms) -> step down Balanced -> Eco (cadence 3)
            var badBalanced = new RvmBudgetSampleWindow
            {
                AvgInferMs = 31.0f,
                InferOverBudgetRatio = 0.40f,
                VsyncOverrunRatio = 0.10f,
                ThermalStatus = 1,
                SampleCount = 30
            };
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(badBalanced).Action);
            var d4 = mon.EvaluateWindow(badBalanced);
            Assert.Equal(RvmBudgetAction.StepDown, d4.Action);
            Assert.Equal(RvmQualityTier.Eco, d4.NextTier);
            Assert.Equal(3, d4.TargetCadenceDivisor);

            // Two bad Eco windows (> 36.0ms or vsync overrun > 30%) -> smooth exit + latched circuit break
            var badEco = new RvmBudgetSampleWindow
            {
                AvgInferMs = 40.0f,
                InferOverBudgetRatio = 0.50f,
                VsyncOverrunRatio = 0.35f,
                ThermalStatus = 1,
                SampleCount = 30
            };
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(badEco).Action);
            var d6 = mon.EvaluateWindow(badEco);
            Assert.Equal(RvmBudgetAction.SmoothExit, d6.Action);
            Assert.True(d6.CircuitBroken);
            Assert.Equal(RvmQualityTier.Off, d6.NextTier);

            // Stays latched until explicit Reset (prevents oscillation)
            var healthy = new RvmBudgetSampleWindow
            {
                AvgInferMs = 5.0f,
                InferOverBudgetRatio = 0f,
                VsyncOverrunRatio = 0f,
                ThermalStatus = 0,
                SampleCount = 30
            };
            Assert.True(mon.EvaluateWindow(healthy).CircuitBroken);
        }

        [Fact]
        public void BudgetMonitor_ThermalStepDownRecoveryHysteresisAndCriticalImmediateExit()
        {
            var mon = new RvmBudgetMonitor();
            mon.Reset(RvmQualityTier.High);

            // Thermal MODERATE (2) immediately caps High -> Balanced
            var dMod = mon.EvaluateWindow(new RvmBudgetSampleWindow
            {
                AvgInferMs = 9.0f,
                ThermalStatus = 2,
                SampleCount = 30
            });
            Assert.Equal(RvmBudgetAction.StepDown, dMod.Action);
            Assert.Equal(RvmQualityTier.Balanced, dMod.NextTier);

            // Thermal drops to LIGHT (1) with low load: requires BOTH >= 15s cooldown AND 3 consecutive healthy windows
            var coolFastShort = new RvmBudgetSampleWindow
            {
                AvgInferMs = 10.0f, // <= 18.5 * 0.68 = 12.58ms
                VsyncOverrunRatio = 0.02f,
                ThermalStatus = 1,
                SampleCount = 30,
                WindowDurationSeconds = 2.0f // 3 windows = 6s < 15s cooldown -> must NOT oscillate up yet
            };
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(coolFastShort).Action);
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(coolFastShort).Action);
            Assert.Equal(RvmBudgetAction.Hold, mon.EvaluateWindow(coolFastShort).Action);
            Assert.Equal(RvmQualityTier.Balanced, mon.CurrentTier);

            // Once cooldown (>= 15s) passes while still healthy, steps back up to High
            var coolFastAfterCooldown = new RvmBudgetSampleWindow
            {
                AvgInferMs = 10.0f,
                VsyncOverrunRatio = 0.02f,
                ThermalStatus = 1,
                SampleCount = 30,
                WindowDurationSeconds = 10.0f // cumulative 16s >= 15s
            };
            var dUp = mon.EvaluateWindow(coolFastAfterCooldown);
            Assert.Equal(RvmBudgetAction.StepUp, dUp.Action);
            Assert.Equal(RvmQualityTier.High, dUp.NextTier);
            Assert.Equal(1, dUp.TargetCadenceDivisor);

            // Catastrophic single-frame stall guard (>= 3 consecutive >= 120ms frames) exits immediately
            var monCat = new RvmBudgetMonitor();
            monCat.Reset(RvmQualityTier.High);
            var dCat = monCat.EvaluateWindow(new RvmBudgetSampleWindow
            {
                AvgInferMs = 135.0f,
                MaxInferMs = 150.0f,
                ThermalStatus = 0,
                SampleCount = 3,
                ConsecutiveCatastrophicFrames = RvmMattingRules.ConsecutiveCatastrophicLimit
            });
            Assert.Equal(RvmBudgetAction.SmoothExit, dCat.Action);
            Assert.True(dCat.CircuitBroken);
            Assert.Equal("catastrophic_infer_exit", dCat.Reason);

            // Thermal CRITICAL (4) exits immediately regardless of sample count
            var dCrit = mon.EvaluateWindow(new RvmBudgetSampleWindow
            {
                AvgInferMs = 8.0f,
                ThermalStatus = 4,
                SampleCount = 1
            });
            Assert.Equal(RvmBudgetAction.SmoothExit, dCrit.Action);
            Assert.True(dCrit.CircuitBroken);
            Assert.Equal("thermal_critical", dCrit.Reason);
        }

        // ==================== Recurrent State Reset & A/V Sync Latency Alignment ====================

        [Fact]
        public void RecurrentStateReset_TriggersOnSeekSourceSwitchGenerationTierAndProjection()
        {
            // Normal sequential 30fps playback (33ms delta) keeps recurrent state intact
            Assert.False(RvmMattingRules.ShouldResetRecurrentState(
                1, 1, 1000L, 1033L, "vidA", "vidA", RvmQualityTier.High, RvmQualityTier.High, 0, 0));

            // Backward seek resets recurrent state
            Assert.True(RvmMattingRules.ShouldResetRecurrentState(
                1, 1, 5000L, 4800L, "vidA", "vidA", RvmQualityTier.High, RvmQualityTier.High, 0, 0));

            // Large forward jump resets recurrent state
            Assert.True(RvmMattingRules.ShouldResetRecurrentState(
                1, 1, 5000L, 6200L, "vidA", "vidA", RvmQualityTier.High, RvmQualityTier.High, 0, 0));

            // Generation bump (Seek / track commit) resets recurrent state
            Assert.True(RvmMattingRules.ShouldResetRecurrentState(
                1, 2, 1000L, 1033L, "vidA", "vidA", RvmQualityTier.High, RvmQualityTier.High, 0, 0));

            // Source switch resets recurrent state
            Assert.True(RvmMattingRules.ShouldResetRecurrentState(
                1, 1, 1000L, 1033L, "vidA", "vidB", RvmQualityTier.High, RvmQualityTier.High, 0, 0));

            // Quality tier resolution change resets recurrent state
            Assert.True(RvmMattingRules.ShouldResetRecurrentState(
                1, 1, 1000L, 1033L, "vidA", "vidA", RvmQualityTier.High, RvmQualityTier.Balanced, 0, 0));

            // Flat <-> VR180 projection switch resets recurrent state
            Assert.True(RvmMattingRules.ShouldResetRecurrentState(
                1, 1, 1000L, 1033L, "vidA", "vidA", RvmQualityTier.High, RvmQualityTier.High, 0, 1));
        }

        [Fact]
        public void LatencyAlignment_AudioDelayDeadbandAndMaskRingMatching()
        {
            Assert.Equal(0, RvmMattingRules.ComputeAudioSyncDelayMs(45, 16f, rvmActive: false, rvmExiting: false));
            Assert.Equal(45, RvmMattingRules.ComputeAudioSyncDelayMs(45, 16f, rvmActive: true, rvmExiting: false));
            // Slow inference pushes delay up to infer + headroom (50 + 14 = 64ms > 45ms)
            Assert.Equal(64, RvmMattingRules.ComputeAudioSyncDelayMs(45, 50f, rvmActive: true, rvmExiting: false));
            // Clamped at MaxAudioSyncDelayMs (180ms)
            Assert.Equal(RvmMattingRules.MaxAudioSyncDelayMs, RvmMattingRules.ComputeAudioSyncDelayMs(250, 120f, rvmActive: true, rvmExiting: false));

            // Deadband avoids SpatialAudio thrashing (< 4ms ignored; reset to 0 always applied)
            Assert.False(RvmMattingRules.ShouldUpdateAudioSyncDelay(48, 50));
            Assert.True(RvmMattingRules.ShouldUpdateAudioSyncDelay(48, 52));
            Assert.True(RvmMattingRules.ShouldUpdateAudioSyncDelay(2, 0));

            // Mask ring selection: matches exact generation and closest PTS within tolerance
            var slots = new[]
            {
                new RvmMaskSlotMeta { FrameSeq = 10, PtsUs = 1_000_000L, Generation = 1, Valid = true },
                new RvmMaskSlotMeta { FrameSeq = 11, PtsUs = 1_033_333L, Generation = 2, Valid = true },
                new RvmMaskSlotMeta { FrameSeq = 12, PtsUs = 1_066_666L, Generation = 2, Valid = true }
            };
            Assert.Equal(1, RvmMattingRules.SelectMatchedMaskSlot(slots, 1_040_000L, expectedGeneration: 2));
            Assert.Equal(2, RvmMattingRules.SelectMatchedMaskSlot(slots, 1_070_000L, expectedGeneration: 2));
            // Wrong generation slot (idx 0, exact PTS 1_000_000) is skipped in favor of matching gen 2 (idx 1)
            Assert.Equal(1, RvmMattingRules.SelectMatchedMaskSlot(slots, 1_000_000L, expectedGeneration: 2));
            // No matching generation at all never matches even when PTS is exact
            Assert.Equal(-1, RvmMattingRules.SelectMatchedMaskSlot(slots, 1_000_000L, expectedGeneration: 3));
            // Too-stale mask (> 120ms skew) rejected cleanly
            Assert.Equal(-1, RvmMattingRules.SelectMatchedMaskSlot(slots, 1_300_000L, expectedGeneration: 2));
        }

        // ==================== Model Manifest & Integrity Validation ====================

        [Fact]
        public void ModelValidation_EnforcesHttpsSafePathSizeMagicAndSha256()
        {
            byte[] validMagic = new byte[] { 0x20, 0x00, 0x00, 0x00, (byte)'T', (byte)'F', (byte)'L', (byte)'3' };
            byte[] badMagic = new byte[] { 0x00, 0x00, 0x00, 0x00, (byte)'P', (byte)'K', 0x03, 0x04 };
            string pinSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

            var defaultManifest = RvmModelManifest.DefaultPicoMobileNetV3;
            Assert.True(RvmMattingRules.IsValidSha256Hex(defaultManifest.ExpectedSha256));
            Assert.Equal(RvmModelManifest.DefaultBundledAssetPath, defaultManifest.BundledAssetPath);
            Assert.Equal("", defaultManifest.PrimaryUrl);
            Assert.Equal(RvmModelValidationResult.Valid,
                RvmMattingRules.ValidateModelFileMetadata(
                    defaultManifest, true, 7_696_980L, validMagic, defaultManifest.ExpectedSha256, requirePinnedSha256: true));

            var manifest = defaultManifest;
            manifest.ExpectedSha256 = pinSha;

            Assert.Equal(RvmModelValidationResult.Valid,
                RvmMattingRules.ValidateModelFileMetadata(manifest, true, 7_800_000L, validMagic, pinSha.ToUpperInvariant()));

            Assert.Equal(RvmModelValidationResult.Missing,
                RvmMattingRules.ValidateModelFileMetadata(manifest, false, 0L, null, ""));

            Assert.Equal(RvmModelValidationResult.SizeOutOfRange,
                RvmMattingRules.ValidateModelFileMetadata(manifest, true, 1024L, validMagic, pinSha));

            Assert.Equal(RvmModelValidationResult.InvalidMagic,
                RvmMattingRules.ValidateModelFileMetadata(manifest, true, 7_800_000L, badMagic, pinSha));

            Assert.Equal(RvmModelValidationResult.Sha256Mismatch,
                RvmMattingRules.ValidateModelFileMetadata(manifest, true, 7_800_000L, validMagic,
                    "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"));

            var badPath = manifest;
            badPath.FileName = "../evil.tflite";
            Assert.Equal(RvmModelValidationResult.UnsafePath,
                RvmMattingRules.ValidateModelFileMetadata(badPath, true, 7_800_000L, validMagic, pinSha));

            var httpUrl = manifest;
            httpUrl.PrimaryUrl = "http://insecure.example.com/rvm.tflite";
            Assert.Equal(RvmModelValidationResult.UnsafeUrl,
                RvmMattingRules.ValidateModelFileMetadata(httpUrl, true, 7_800_000L, validMagic, pinSha));

            // Strict release mode rejects unpinned empty SHA-256
            var unpinned = manifest;
            unpinned.ExpectedSha256 = "";
            Assert.Equal(RvmModelValidationResult.Sha256Mismatch,
                RvmMattingRules.ValidateModelFileMetadata(unpinned, true, 7_800_000L, validMagic, pinSha, requirePinnedSha256: true));
            Assert.Equal(RvmModelValidationResult.Valid,
                RvmMattingRules.ValidateModelFileMetadata(unpinned, true, 7_800_000L, validMagic, pinSha, requirePinnedSha256: false));
        }

        // ==================== Alpha Matte Curve & Inference Dimensions ====================

        [Fact]
        public void AlphaMatteCurveAndInferenceDimensions_AreMonotonicBoundedAndPortraitAware()
        {
            // When mix == 0 (off / faded out), output alpha is always 1.0 (opaque passthrough bypassed)
            Assert.Equal(1f, RvmMattingRules.EvaluateAlphaMaskPixel(0f, 0.42f, 0.16f, 0.25f, mixWeight: 0f), 5);
            // Full background (raw=0) -> 0.0 when mix == 1
            Assert.Equal(0f, RvmMattingRules.EvaluateAlphaMaskPixel(0f, 0.42f, 0.16f, 0.25f, mixWeight: 1f), 5);
            // Full foreground (raw=1) -> 1.0 when mix == 1
            Assert.Equal(1f, RvmMattingRules.EvaluateAlphaMaskPixel(1f, 0.42f, 0.16f, 0.25f, mixWeight: 1f), 5);
            // Foreground boost increases semi-transparent hair edge opacity without breaking [0,1]
            float noBoost = RvmMattingRules.EvaluateAlphaMaskPixel(0.42f, 0.42f, 0.16f, 0f, 1f);
            float boosted = RvmMattingRules.EvaluateAlphaMaskPixel(0.42f, 0.42f, 0.16f, 0.8f, 1f);
            Assert.True(boosted > noBoost && boosted < 1f);

            // Dimensions swap for portrait mono, stay landscape for SBS VR180
            RvmMattingRules.ComputeInferenceDimensions(1080, 1920, 0, RvmQualityTier.High, out int pw, out int ph);
            Assert.Equal(RvmMattingRules.HighInferHeight, pw);
            Assert.Equal(RvmMattingRules.HighInferWidth, ph);

            RvmMattingRules.ComputeInferenceDimensions(3840, 1920, 1, RvmQualityTier.Balanced, out int sw, out int sh);
            Assert.Equal(512, sw);
            Assert.Equal(288, sh);

            RvmMattingRules.ComputeInferenceDimensions(3840, 2160, 0, RvmQualityTier.Eco, out int ew, out int eh);
            Assert.Equal(512, ew);
            Assert.Equal(288, eh);
        }

        [Fact]
        public void EvaluateEligibility_RejectsDolbyVisionProfile5OnQuest3AndPico()
        {
            var questDv5 = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.Quest3,
                IsPicoRuntime = false,
                IsEmulator = false,
                ProjectionMode = 0,
                Vr180PopOutEnabled = true,
                SourceWidth = 3840,
                SourceHeight = 2160,
                HasVideoFrame = true,
                ProjectionAlphaRejected = false,
                IsDolbyVisionProfile5 = true,
                ThermalStatus = 0
            });
            Assert.False(questDv5.Allowed);
            Assert.Contains("Profile 5", questDv5.BlockReason);

            var picoDv5 = RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = HeadsetPlatformId.PicoSpacePro,
                IsPicoRuntime = true,
                IsEmulator = false,
                ProjectionMode = 0,
                Vr180PopOutEnabled = true,
                SourceWidth = 3840,
                SourceHeight = 2160,
                HasVideoFrame = true,
                ProjectionAlphaRejected = false,
                IsDolbyVisionProfile5 = true,
                ThermalStatus = 0
            });
            Assert.False(picoDv5.Allowed);
            Assert.Contains("Profile 5", picoDv5.BlockReason);
        }
    }
}
