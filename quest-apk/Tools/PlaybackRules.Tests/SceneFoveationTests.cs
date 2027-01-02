using ABPlayer;
using ABPlayer.SceneKit;
using Xunit;

namespace PlaybackRules.Tests
{
    public class SceneFoveationTests
    {
        [Fact]
        public void PassthroughModes_IgnoreSceneFoveation()
        {
            Assert.Equal(
                SceneFoveationRules.PassthroughPlayback,
                SceneFoveationRules.Resolve(envActiveOrEntering: false, panelMode: false, SceneFoveation.Off));
            Assert.Equal(
                SceneFoveationRules.PassthroughPanel,
                SceneFoveationRules.Resolve(envActiveOrEntering: false, panelMode: true, SceneFoveation.High));
        }

        [Theory]
        [InlineData(SceneFoveation.Default, FoveationTier.Medium, false)]
        [InlineData(SceneFoveation.Off, FoveationTier.Off, false)]
        [InlineData(SceneFoveation.Low, FoveationTier.Low, false)]
        [InlineData(SceneFoveation.Medium, FoveationTier.Medium, false)]
        [InlineData(SceneFoveation.High, FoveationTier.High, false)]
        [InlineData(SceneFoveation.LowDynamic, FoveationTier.Low, true)]
        [InlineData(SceneFoveation.MediumDynamic, FoveationTier.Medium, true)]
        [InlineData(SceneFoveation.HighDynamic, FoveationTier.High, true)]
        public void VirtualEnvironment_StrictlyHonorsDeclaredFoveation(
            SceneFoveation declared, FoveationTier expectedTier, bool expectedDynamic)
        {
            var playback = SceneFoveationRules.Resolve(envActiveOrEntering: true, panelMode: false, declared);
            var panel = SceneFoveationRules.Resolve(envActiveOrEntering: true, panelMode: true, declared);

            var expected = new FoveationConfig(expectedTier, expectedDynamic);
            Assert.Equal(expected, playback);
            Assert.Equal(expected, panel);
        }

        [Theory]
        [InlineData((SceneFoveation)(-1))]
        [InlineData((SceneFoveation)99)]
        public void OutOfRangeEnum_SanitizesToHostDefault(SceneFoveation raw)
        {
            Assert.False(SceneFoveationRules.IsDefined(raw));
            Assert.Equal(SceneFoveation.Default, SceneFoveationRules.Sanitize(raw));
            Assert.Equal(
                SceneFoveationRules.DefaultVirtualEnvironment,
                SceneFoveationRules.Resolve(envActiveOrEntering: true, panelMode: false, raw));
        }

        [Fact]
        public void ResolveEffective_LayersTuningOverSceneDeclaration()
        {
            Assert.Equal(SceneFoveation.Off, SceneFoveationRules.ResolveEffective(SceneFoveation.Off, null));
            Assert.Equal(SceneFoveation.Low, SceneFoveationRules.ResolveEffective(SceneFoveation.Off, SceneFoveation.Low));
            Assert.Equal(SceneFoveation.Default, SceneFoveationRules.ResolveEffective(SceneFoveation.Off, SceneFoveation.Default));
            Assert.Equal(SceneFoveation.Default, SceneFoveationRules.ResolveEffective((SceneFoveation)42, null));
        }

        [Theory]
        [InlineData("default", SceneFoveation.Default)]
        [InlineData("AUTO", SceneFoveation.Default)]
        [InlineData("off", SceneFoveation.Off)]
        [InlineData("None", SceneFoveation.Off)]
        [InlineData("low", SceneFoveation.Low)]
        [InlineData("medium", SceneFoveation.Medium)]
        [InlineData("med", SceneFoveation.Medium)]
        [InlineData("high", SceneFoveation.High)]
        [InlineData("lowDynamic", SceneFoveation.LowDynamic)]
        [InlineData("low-dynamic", SceneFoveation.LowDynamic)]
        [InlineData("low_dynamic", SceneFoveation.LowDynamic)]
        [InlineData("dynamic low", SceneFoveation.LowDynamic)]
        [InlineData("medium-dynamic", SceneFoveation.MediumDynamic)]
        [InlineData("high_dynamic", SceneFoveation.HighDynamic)]
        [InlineData("0", SceneFoveation.Default)]
        [InlineData("1", SceneFoveation.Off)]
        [InlineData("5", SceneFoveation.LowDynamic)]
        [InlineData("7", SceneFoveation.HighDynamic)]
        public void TryParse_AcceptsValidNamesAliasesAndIntegers(string raw, SceneFoveation expected)
        {
            Assert.True(SceneFoveationRules.TryParse(raw, out var parsed));
            Assert.Equal(expected, parsed);
            Assert.True(SceneFoveationRules.TryParse(SceneFoveationRules.FormatCanonical(parsed), out var roundTripped));
            Assert.Equal(expected, roundTripped);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("ultra")]
        [InlineData("hightop")]
        [InlineData("-1")]
        [InlineData("8")]
        [InlineData("999")]
        public void TryParse_RejectsInvalidValues(string raw)
        {
            Assert.False(SceneFoveationRules.TryParse(raw, out _));
        }

        [Fact]
        public void CanUsePicoAdaptiveSceneFoveation_AllowsCatalogAndCompositorQuadPlaybackOnly()
        {
            // Catalog / panel mode in Default virtual environment
            Assert.True(SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: true, hiddenForPanorama: false, photoOpen: false,
                effectiveSceneFoveation: SceneFoveation.Default, panelMode: true,
                hasVideoPlayer: false, usingMeshVideoOutput: true, panoramaActive: false));

            // Independent OpenXR compositor quad video playback in Default virtual environment
            Assert.True(SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: true, hiddenForPanorama: false, photoOpen: false,
                effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));

            // Excludes scene-mesh video output (e.g. PreferSceneQuad=false, foreground occlusion, or mesh 3D fallback)
            Assert.False(SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: true, hiddenForPanorama: false, photoOpen: false,
                effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: true, panoramaActive: false));

            // Excludes VR180/VR360 panorama playback and hidden-for-pano state
            Assert.False(SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: true, hiddenForPanorama: false, photoOpen: false,
                effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: true));
            Assert.False(SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: true, hiddenForPanorama: true, photoOpen: false,
                effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));

            // Excludes photo viewer and passthrough
            Assert.False(SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: true, hiddenForPanorama: false, photoOpen: true,
                effectiveSceneFoveation: SceneFoveation.Default, panelMode: true,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));
            Assert.False(SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: false, hiddenForPanorama: false, photoOpen: false,
                effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));
        }

        [Theory]
        [InlineData(SceneFoveation.Off)]
        [InlineData(SceneFoveation.Low)]
        [InlineData(SceneFoveation.Medium)]
        [InlineData(SceneFoveation.High)]
        [InlineData(SceneFoveation.LowDynamic)]
        [InlineData(SceneFoveation.MediumDynamic)]
        [InlineData(SceneFoveation.HighDynamic)]
        public void CanUsePicoAdaptiveSceneFoveation_ExcludesExplicitSceneDeclarations(SceneFoveation explicitPolicy)
        {
            Assert.False(SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: true, hiddenForPanorama: false, photoOpen: false,
                effectiveSceneFoveation: explicitPolicy, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));
        }

        [Theory]
        [InlineData(4)]  // ~75 FPS at 90Hz: 1 double-VSync (22.2ms) + 4 single-VSync (11.1ms)
        [InlineData(7)]  // ~80 FPS at 90Hz: 1 double-VSync (22.2ms) + 7 single-VSync (11.1ms)
        [InlineData(10)] // ~82.5 FPS at 90Hz: 1 double-VSync (22.2ms) + 10 single-VSync (11.1ms)
        [InlineData(11)] // ~83.1 FPS at 90Hz: 1 double-VSync (22.2ms) + 11 single-VSync (11.1ms)
        public void StepPicoAdaptiveFoveationBudget_PlaybackTriggersAcross76To83FpsMildDropBand(int healthyFramesPerDrop)
        {
            const float hz = 90f;
            const float hitDt = 1f / hz;
            const float missDt = 2f / hz;
            float budget = 0f;
            bool triggered = false;
            int cycleLen = healthyFramesPerDrop + 1;

            // Simulate up to 8 seconds of playback; all 75-83 FPS bands must trigger cleanly.
            for (int f = 0; f < 720 && !triggered; f++)
            {
                float dt = (f % cycleLen == 0) ? missDt : hitDt;
                triggered = SceneFoveationRules.StepPicoAdaptiveFoveationBudget(ref budget, dt, hz, panelMode: false);
            }

            Assert.True(triggered);
            Assert.Equal(0f, budget);
        }

        [Theory]
        [InlineData(34)] // ~87.5 FPS at 90Hz: 1 double-VSync every 35 frames
        [InlineData(58)] // ~88.5 FPS at 90Hz: 1 double-VSync every 59 frames
        public void StepPicoAdaptiveFoveationBudget_PlaybackDoesNotFalseTriggerOnHealthy87To90Fps(int healthyFramesPerDrop)
        {
            const float hz = 90f;
            const float hitDt = 1f / hz;
            const float missDt = 2f / hz;
            float budget = 0f;
            int cycleLen = healthyFramesPerDrop + 1;

            // Simulate 30 seconds of playback; healthy >=87.5 FPS scenes must stay at Off.
            for (int f = 0; f < 2700; f++)
            {
                float dt = (f % cycleLen == 0) ? missDt : hitDt;
                Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationBudget(ref budget, dt, hz, panelMode: false));
            }

            Assert.True(budget < SceneFoveationRules.PicoPlaybackTriggerSeconds * 0.25f);
        }

        [Theory]
        [InlineData(90f)]
        [InlineData(72f)]
        public void PanelSustainedSmallOverrunsRequestOnlyLow(float hz)
        {
            float budget = 0f;
            for (int i = 0; i < 600; i++)
                Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationBudget(ref budget, 1.03f / hz, hz, true));

            int frames = 0;
            while (++frames <= 90 && !SceneFoveationRules.StepPicoAdaptiveFoveationBudget(
                       ref budget, 1.08f / hz, hz, true)) { }
            Assert.InRange(frames, 49, 51);
            Assert.Equal(0f, budget);
            for (int i = 0; i < 600; i++)
                Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationBudget(
                    ref budget, 1.08f / hz, hz, true, FoveationTier.Low));
        }

        [Fact]
        public void StepPicoAdaptiveFoveationBudget_PanelModeKeepsConservativeDrainUntilSustainedDrops()
        {
            const float hz = 90f;
            const float hitDt = 1f / hz;
            const float missDt = 2f / hz;
            float budget = 0f;

            // A single missed VSync between ten on-time frames should drain away.
            for (int f = 0; f < 600; f++)
            {
                float dt = (f % 11 == 0) ? missDt : hitDt;
                Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationBudget(ref budget, dt, hz, panelMode: true));
            }

            // Sustained 45 FPS drops still trigger the next tier.
            budget = 0f;
            bool triggered = false;
            for (int f = 0; f < 60 && !triggered; f++)
            {
                triggered = SceneFoveationRules.StepPicoAdaptiveFoveationBudget(ref budget, missDt, hz, panelMode: true);
            }
            Assert.True(triggered);
            Assert.Equal(0f, budget);

            // Invalid / non-positive timing samples are ignored safely.
            budget = -1f;
            Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationBudget(ref budget, 0f, hz, panelMode: false));
            Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationBudget(ref budget, float.NaN, hz, panelMode: false));
        }

        [Fact]
        public void ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange_PreservesOnlyEligibleDefaultSwitches()
        {
            // Default -> Default virtual environment switch in catalog or compositor-quad playback preserves active Medium FFR.
            Assert.True(SceneFoveationRules.ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
                hasActiveAdaptiveFoveation: true, virtualEnvironmentSelected: true, hiddenForPanorama: false,
                photoOpen: false, effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));
            Assert.True(SceneFoveationRules.ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
                hasActiveAdaptiveFoveation: true, virtualEnvironmentSelected: true, hiddenForPanorama: false,
                photoOpen: false, effectiveSceneFoveation: SceneFoveation.Default, panelMode: true,
                hasVideoPlayer: false, usingMeshVideoOutput: false, panoramaActive: false));

            // Not active yet -> nothing to preserve.
            Assert.False(SceneFoveationRules.ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
                hasActiveAdaptiveFoveation: false, virtualEnvironmentSelected: true, hiddenForPanorama: false,
                photoOpen: false, effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));

            // Returning to passthrough -> must release FFR back to Off.
            Assert.False(SceneFoveationRules.ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
                hasActiveAdaptiveFoveation: true, virtualEnvironmentSelected: false, hiddenForPanorama: false,
                photoOpen: false, effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));

            // Switching to explicit Off (e.g. line-art venue) -> must NOT preserve Medium.
            Assert.False(SceneFoveationRules.ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
                hasActiveAdaptiveFoveation: true, virtualEnvironmentSelected: true, hiddenForPanorama: false,
                photoOpen: false, effectiveSceneFoveation: SceneFoveation.Off, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: false, panoramaActive: false));

            // Switching into mesh video, panorama, or photo -> must release FFR back to Off.
            Assert.False(SceneFoveationRules.ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
                hasActiveAdaptiveFoveation: true, virtualEnvironmentSelected: true, hiddenForPanorama: false,
                photoOpen: false, effectiveSceneFoveation: SceneFoveation.Default, panelMode: false,
                hasVideoPlayer: true, usingMeshVideoOutput: true, panoramaActive: false));
            Assert.False(SceneFoveationRules.ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
                hasActiveAdaptiveFoveation: true, virtualEnvironmentSelected: true, hiddenForPanorama: false,
                photoOpen: true, effectiveSceneFoveation: SceneFoveation.Default, panelMode: true,
                hasVideoPlayer: false, usingMeshVideoOutput: false, panoramaActive: false));
        }

        [Fact]
        public void AdaptiveFoveationLadder_StepsOffLowMediumAndRelaxesOnlyInCleanCatalogMode()
        {
            Assert.Equal(FoveationTier.Low, SceneFoveationRules.NextPicoAdaptiveFoveationTier(FoveationTier.Off));
            Assert.Equal(FoveationTier.Medium, SceneFoveationRules.NextPicoAdaptiveFoveationTier(FoveationTier.Low));
            Assert.Equal(FoveationTier.Medium, SceneFoveationRules.NextPicoAdaptiveFoveationTier(FoveationTier.Medium));

            Assert.Equal(FoveationTier.Low, SceneFoveationRules.PreviousPicoAdaptiveFoveationTier(FoveationTier.Medium));
            Assert.Equal(FoveationTier.Off, SceneFoveationRules.PreviousPicoAdaptiveFoveationTier(FoveationTier.Low));
            Assert.Equal(FoveationTier.Off, SceneFoveationRules.PreviousPicoAdaptiveFoveationTier(FoveationTier.Off));

            const float hz = 90f;
            const float hitDt = 1f / hz;
            const float missDt = 2f / hz;

            // Playback mode never probes downward mid-movie even when frames are clean.
            float healthy = 0f;
            for (int f = 0; f < 600; f++)
            {
                Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationRelax(
                    ref healthy, hitDt, hz, panelMode: false, relaxEligible: true, currentTier: FoveationTier.Medium));
            }
            Assert.Equal(0f, healthy);

            // Ineligible (same heavy scene that triggered FFR) never relaxes -> zero ping-pong.
            for (int f = 0; f < 600; f++)
            {
                Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationRelax(
                    ref healthy, hitDt, hz, panelMode: true, relaxEligible: false, currentTier: FoveationTier.Medium));
            }

            // Eligible catalog scene relaxes one notch after 4.0s of clean 90Hz frames.
            bool relaxed = false;
            int frames = 0;
            for (; frames < 400 && !relaxed; frames++)
            {
                relaxed = SceneFoveationRules.StepPicoAdaptiveFoveationRelax(
                    ref healthy, hitDt, hz, panelMode: true, relaxEligible: true, currentTier: FoveationTier.Medium);
            }
            Assert.True(relaxed);
            Assert.InRange(frames, 358, 362);
            Assert.Equal(0f, healthy);

            // A single missed frame resets the clean streak cleanly.
            for (int f = 0; f < 300; f++)
            {
                Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationRelax(
                    ref healthy, hitDt, hz, panelMode: true, relaxEligible: true, currentTier: FoveationTier.Low));
            }
            Assert.True(healthy > 3.0f);
            Assert.False(SceneFoveationRules.StepPicoAdaptiveFoveationRelax(
                ref healthy, missDt, hz, panelMode: true, relaxEligible: true, currentTier: FoveationTier.Low));
            Assert.Equal(0f, healthy);
        }
    }
}
